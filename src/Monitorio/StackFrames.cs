using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Monitorio;

/// <summary>Turns a <see cref="StackTrace"/> into the <c>stacktrace.frames</c> list of an event.</summary>
internal static class StackFrames
{
    public const int MaxFrames = 100;
    public const int ContextLines = 5;
    public const int MaxLineLength = 1000;
    public const int MaxNameLength = 1000;
    private const long MaxSourceFileBytes = 2 * 1024 * 1024;

    private static readonly Assembly OwnAssembly = typeof(StackFrames).Assembly;

    private static readonly HashSet<string> SdkAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "Monitorio.Sdk.AspNetCore",
        "Monitorio.Sdk.Serilog",
    };

    // The class the compiler generates for an async method or an iterator: <RunAsync>d__4, or <<RunAsync>b__4_0>d for a lambda.
    private static readonly Regex StateMachineType = new(@"^<(?<method>.+)>d(__\d+)?(`\d+)?$", RegexOptions.CultureInvariant);

    // A lambda (<Run>b__4_0) or a local function (<Run>g__Helper|4_0) of the method named in brackets.
    private static readonly Regex GeneratedMethod = new(@"^<(?<method>.+)>(?<kind>[bg])__(?<name>[^|]*)", RegexOptions.CultureInvariant);

    // What follows b__ in a lambda's name: <method ordinal>_<lambda ordinal>, or the lambda ordinal
    // alone when the lambda lives in a closure class. Hot reload adds #<generation> to either number.
    private static readonly Regex LambdaOrdinal = new(@"^(?:\d+(?:#\d+)?_)?(?<ordinal>\d+)(?:#\d+)?$", RegexOptions.CultureInvariant);

    private static readonly string[] HiddenTypes =
    {
        "System.Runtime.CompilerServices.TaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable",
        "System.Runtime.CompilerServices.ValueTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable",
        "System.Runtime.ExceptionServices.ExceptionDispatchInfo",
    };

    /// <summary>
    /// Frames oldest call first, without this library's own frames and the runtime's rethrow
    /// helpers. A stack over <see cref="MaxFrames"/> keeps both ends.
    /// </summary>
    public static List<object?> From(
        StackTrace? trace,
        Dictionary<string, string[]?> sources,
        IList<string>? inAppInclude = null,
        IList<string>? inAppExclude = null)
    {
        var kept = new List<StackFrame>();
        foreach (var frame in trace?.GetFrames() ?? Array.Empty<StackFrame>())
        {
            if (frame?.GetMethod() is { } method && !IsLeftOut(method))
            {
                kept.Add(frame);
            }
        }

        kept.Reverse();
        if (kept.Count > MaxFrames)
        {
            kept.RemoveRange(MaxFrames / 2, kept.Count - MaxFrames);
        }

        var frames = new List<object?>(kept.Count);
        foreach (var frame in kept)
        {
            frames.Add(Describe(frame, frame.GetMethod()!, sources, inAppInclude, inAppExclude));
        }

        return frames;
    }

    private static bool IsLeftOut(MethodBase method)
    {
        var type = method.DeclaringType;
        if (type is null)
        {
            return false;
        }

        if (IsSdkAssembly(type.Assembly))
        {
            return true;
        }

        var typeName = type.FullName ?? string.Empty;
        foreach (var hidden in HiddenTypes)
        {
            if (typeName.StartsWith(hidden, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return IsMarkedHidden(method) || IsMarkedHidden(type);
    }

    internal static bool IsSdkAssembly(Assembly assembly) =>
        assembly == OwnAssembly || IsSdkAssemblyName(assembly.GetName().Name);

    internal static bool IsSdkAssemblyName(string? assemblyName) =>
        !string.IsNullOrEmpty(assemblyName) && SdkAssemblies.Contains(assemblyName!);

    private static bool IsMarkedHidden(MemberInfo member)
    {
        try
        {
            foreach (var attribute in member.GetCustomAttributesData())
            {
                if (attribute.AttributeType.FullName == "System.Diagnostics.StackTraceHiddenAttribute")
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // Attributes that cannot be loaded say nothing about the frame.
        }

        return false;
    }

    private static Dictionary<string, object?> Describe(
        StackFrame frame,
        MethodBase method,
        Dictionary<string, string[]?> sources,
        IList<string>? inAppInclude,
        IList<string>? inAppExclude)
    {
        var type = method.DeclaringType;
        var function = method.Name;
        while (type is not null && type.Name.StartsWith("<", StringComparison.Ordinal))
        {
            var stateMachine = StateMachineType.Match(type.Name);
            if (function == "MoveNext" && stateMachine.Success)
            {
                function = stateMachine.Groups["method"].Value;
            }

            type = type.DeclaringType;
        }

        if (type is { IsGenericType: true, IsGenericTypeDefinition: false })
        {
            type = type.GetGenericTypeDefinition();
        }

        var described = new Dictionary<string, object?>();
        string? path = null;
        var line = 0;
        try
        {
            path = frame.GetFileName();
            line = frame.GetFileLineNumber();
        }
        catch (Exception)
        {
            // No file information is available for this frame.
        }

        if (!string.IsNullOrEmpty(path))
        {
            described["filename"] = Cut(path!.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1));
            described["abs_path"] = Cut(path);
        }

        described["function"] = Cut(SourceName(function));
        if (type is not null)
        {
            described["module"] = Cut(type.FullName ?? type.Name);
        }

        if (line > 0)
        {
            described["lineno"] = line;
            AddSourceContext(described, path, line, sources);
        }

        described["in_app"] = IsInApp(type, inAppInclude, inAppExclude);
        return described;
    }

    /// <summary>
    /// The name a frame gets for a compiler-generated method: <c>Run { &lt;lambda_2&gt; }</c> for a
    /// lambda of <c>Run</c>, <c>Run { Helper }</c> for its local function <c>Helper</c>.
    /// </summary>
    /// <remarks>
    /// The server groups events by the module and function of the in-app frames, so each lambda of a
    /// method needs a name of its own: a minimal-API application declares every handler in one
    /// method. The number is the one the compiler gives the lambda within its method (lambdas and
    /// local functions share one count). It does not depend on the target framework or on the
    /// other members of the type. It changes when a lambda or a local function is added to or
    /// removed from the same method ahead of it.
    /// </remarks>
    internal static string SourceName(string method)
    {
        var generated = GeneratedMethod.Match(method);
        if (!generated.Success)
        {
            return method;
        }

        var name = generated.Groups["name"].Value;
        string inner;
        if (generated.Groups["kind"].Value == "g")
        {
            inner = name;
        }
        else
        {
            var ordinal = LambdaOrdinal.Match(name);
            inner = ordinal.Success ? $"<lambda_{ordinal.Groups["ordinal"].Value}>" : "<lambda>";
        }

        return $"{SourceName(generated.Groups["method"].Value)} {{ {inner} }}";
    }

    private static bool IsInApp(Type? type, IList<string>? include, IList<string>? exclude)
    {
        if (type is null)
        {
            return false;
        }

        var fullName = type.FullName ?? type.Name;
        if (MatchesAny(fullName, include))
        {
            return true;
        }

        if (MatchesAny(fullName, exclude))
        {
            return false;
        }

        return !IsFrameworkAssembly(type.Assembly.GetName().Name);
    }

    private static bool MatchesAny(string fullName, IList<string>? prefixes)
    {
        if (prefixes is null || prefixes.Count == 0)
        {
            return false;
        }

        try
        {
            foreach (var prefix in prefixes)
            {
                if (!string.IsNullOrEmpty(prefix) && fullName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // Ignore unreadable prefix lists.
        }

        return false;
    }

    private static bool IsFrameworkAssembly(string? name) =>
        !string.IsNullOrEmpty(name)
        && (name!.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || name.Equals("System", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Serilog", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Serilog.", StringComparison.OrdinalIgnoreCase));

    private static void AddSourceContext(Dictionary<string, object?> frame, string? path, int line, Dictionary<string, string[]?> sources)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (!sources.TryGetValue(path!, out var lines))
        {
            lines = ReadLines(path!);
            sources[path!] = lines;
        }

        if (lines is null || line > lines.Length)
        {
            return;
        }

        var index = line - 1;
        var before = new List<object?>();
        for (var i = Math.Max(0, index - ContextLines); i < index; i++)
        {
            before.Add(Cut(lines[i], MaxLineLength));
        }

        var after = new List<object?>();
        for (var i = index + 1; i < Math.Min(lines.Length, index + 1 + ContextLines); i++)
        {
            after.Add(Cut(lines[i], MaxLineLength));
        }

        frame["context_line"] = Cut(lines[index], MaxLineLength);
        frame["pre_context"] = before;
        frame["post_context"] = after;
    }

    private static string[]? ReadLines(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length <= MaxSourceFileBytes ? File.ReadAllLines(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Cut(string text, int length = MaxNameLength) =>
        text.Length <= length ? text : text.Substring(0, length);
}
