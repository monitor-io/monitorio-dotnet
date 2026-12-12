using System;
using System.Collections.Generic;
using System.Linq;

namespace Monitorio;

/// <summary>Severity of a <see cref="MonitorioBreadcrumb"/>.</summary>
public enum BreadcrumbLevel
{
    /// <summary>Diagnostic detail.</summary>
    Debug = -1,

    /// <summary>Informational. The default level.</summary>
    Info = 0,

    /// <summary>Something unexpected that did not stop execution.</summary>
    Warning = 1,

    /// <summary>An error occurred.</summary>
    Error = 2,

    /// <summary>A fatal condition occurred.</summary>
    Fatal = 3,
}

/// <summary>A timestamped event recorded in a <see cref="MonitorioScope"/> leading up to an error.</summary>
public sealed class MonitorioBreadcrumb
{
    /// <summary>Creates a breadcrumb.</summary>
    public MonitorioBreadcrumb(
        string? message = null,
        string? category = null,
        BreadcrumbLevel level = BreadcrumbLevel.Info,
        IDictionary<string, string>? data = null,
        string? type = null,
        DateTimeOffset? timestamp = null)
    {
        Timestamp = timestamp ?? DateTimeOffset.UtcNow;
        Message = message;
        Category = category;
        Level = level;
        Type = type;
        Data = CopyDictionary(data);
    }

    /// <summary>When the breadcrumb was recorded.</summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>Human-readable message describing the breadcrumb.</summary>
    public string? Message { get; set; }

    /// <summary>Dotted category identifying the source, for example <c>http</c> or <c>auth</c>.</summary>
    public string? Category { get; set; }

    /// <summary>Severity level of the breadcrumb.</summary>
    public BreadcrumbLevel Level { get; set; }

    /// <summary>Breadcrumb type, for example <c>default</c>, <c>http</c> or <c>navigation</c>.</summary>
    public string? Type { get; set; }

    /// <summary>Additional key-value metadata associated with the breadcrumb.</summary>
    public IDictionary<string, string>? Data { get; set; }

    internal MonitorioBreadcrumb Clone() =>
        new(Message, Category, Level, Data, Type, Timestamp);

    internal static Dictionary<string, string>? CopyDictionary(IDictionary<string, string>? source)
    {
        if (source is null)
        {
            return null;
        }

        var copy = new Dictionary<string, string>();
        try
        {
            foreach (var entry in source)
            {
                if (!string.IsNullOrEmpty(entry.Key) && entry.Value is not null)
                {
                    copy[entry.Key] = entry.Value;
                }
            }
        }
        catch (Exception)
        {
            // Keep entries read before enumeration failed.
        }

        return copy.Count == 0 ? null : copy;
    }
}

/// <summary>Information about the user affected by an error event.</summary>
public sealed class MonitorioUser
{
    private IDictionary<string, string>? _other;

    /// <summary>Unique identifier of the user.</summary>
    public string? Id { get; set; }

    /// <summary>Username of the user.</summary>
    public string? Username { get; set; }

    /// <summary>Email address of the user.</summary>
    public string? Email { get; set; }

    /// <summary>IP address of the user.</summary>
    public string? IpAddress { get; set; }

    /// <summary>Additional string fields attached to the user object.</summary>
    public IDictionary<string, string> Other
    {
        get => _other ??= new Dictionary<string, string>();
        set => _other = value;
    }

    internal IDictionary<string, string>? OtherOrNull => _other;

    internal MonitorioUser Clone() => new()
    {
        Id = Id,
        Username = Username,
        Email = Email,
        IpAddress = IpAddress,
        _other = MonitorioBreadcrumb.CopyDictionary(_other),
    };
}

/// <summary>HTTP request details attached to an error event.</summary>
public sealed class MonitorioRequest
{
    private IDictionary<string, string>? _headers;
    private IDictionary<string, string>? _env;

    /// <summary>Full request URL without the query string.</summary>
    public string? Url { get; set; }

    /// <summary>HTTP method, for example <c>GET</c> or <c>POST</c>.</summary>
    public string? Method { get; set; }

    /// <summary>Query string of the request.</summary>
    public string? QueryString { get; set; }

    /// <summary>HTTP request headers.</summary>
    public IDictionary<string, string> Headers
    {
        get => _headers ??= new Dictionary<string, string>();
        set => _headers = value;
    }

    /// <summary>Raw Cookie header value.</summary>
    public string? Cookies { get; set; }

    /// <summary>Submitted request payload.</summary>
    public object? Data { get; set; }

    /// <summary>Server and CGI environment variables for the request.</summary>
    public IDictionary<string, string> Env
    {
        get => _env ??= new Dictionary<string, string>();
        set => _env = value;
    }

    internal IDictionary<string, string>? HeadersOrNull => _headers;

    internal IDictionary<string, string>? EnvOrNull => _env;

    internal MonitorioRequest Clone() => new()
    {
        Url = Url,
        Method = Method,
        QueryString = QueryString,
        _headers = MonitorioBreadcrumb.CopyDictionary(_headers),
        Cookies = Cookies,
        Data = Data,
        _env = MonitorioBreadcrumb.CopyDictionary(_env),
    };
}

/// <summary>
/// Ambient context attached to error events captured in the current scope. Thread-safe for
/// concurrent reads and writes.
/// </summary>
public sealed class MonitorioScope
{
    private readonly object _lock = new();
    private readonly Func<int> _maxBreadcrumbs;
    private readonly Dictionary<string, string> _tags = new();
    private readonly Dictionary<string, object?> _contexts = new();
    private readonly Dictionary<string, object?> _extra = new();
    private Queue<MonitorioBreadcrumb> _breadcrumbs = new();
    private readonly List<Action<MonitorioScope>> _evaluators = new();

    private MonitorioUser? _user;
    private MonitorioRequest? _request;
    private string? _transaction;
    private CaptureLevel? _level;
    private string[]? _fingerprint;

    internal MonitorioScope(Func<int> maxBreadcrumbs) => _maxBreadcrumbs = maxBreadcrumbs;

    /// <summary>User attached to events captured in this scope.</summary>
    public MonitorioUser? User
    {
        get
        {
            lock (_lock)
            {
                return _user;
            }
        }

        set
        {
            lock (_lock)
            {
                _user = value;
            }
        }
    }

    /// <summary>HTTP request details attached to events captured in this scope.</summary>
    public MonitorioRequest? Request
    {
        get
        {
            lock (_lock)
            {
                return _request;
            }
        }

        set
        {
            lock (_lock)
            {
                _request = value;
            }
        }
    }

    /// <summary>Transaction or route name attached to events captured in this scope.</summary>
    public string? Transaction
    {
        get
        {
            lock (_lock)
            {
                return _transaction;
            }
        }

        set
        {
            lock (_lock)
            {
                _transaction = value;
            }
        }
    }

    /// <summary>Default severity for events captured in this scope when the capture call sets none.</summary>
    public CaptureLevel? Level
    {
        get
        {
            lock (_lock)
            {
                return _level;
            }
        }

        set
        {
            lock (_lock)
            {
                _level = value;
            }
        }
    }

    /// <summary>Default grouping fingerprint for events captured in this scope when the capture call sets none.</summary>
    public IEnumerable<string>? Fingerprint
    {
        get
        {
            lock (_lock)
            {
                return _fingerprint is null ? null : (string[])_fingerprint.Clone();
            }
        }

        set
        {
            string[]? copy = null;
            if (value is not null)
            {
                var list = new List<string>();
                foreach (var part in value)
                {
                    if (part is not null)
                    {
                        list.Add(part);
                    }
                }

                copy = list.Count == 0 ? null : list.ToArray();
            }

            lock (_lock)
            {
                _fingerprint = copy;
            }
        }
    }

    /// <summary>Snapshot of tags currently set on this scope.</summary>
    public IReadOnlyDictionary<string, string> Tags
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, string>(_tags);
            }
        }
    }

    /// <summary>Snapshot of structured contexts currently set on this scope.</summary>
    public IReadOnlyDictionary<string, object?> Contexts
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, object?>(_contexts);
            }
        }
    }

    /// <summary>Snapshot of extra data currently set on this scope.</summary>
    public IReadOnlyDictionary<string, object?> Extra
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, object?>(_extra);
            }
        }
    }

    /// <summary>Snapshot of breadcrumbs currently recorded on this scope, oldest first.</summary>
    public IReadOnlyList<MonitorioBreadcrumb> Breadcrumbs
    {
        get
        {
            lock (_lock)
            {
                return _breadcrumbs.Select(b => b.Clone()).ToArray();
            }
        }
    }

    /// <summary>Sets a tag on this scope.</summary>
    public void SetTag(string key, string value)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_lock)
        {
            if (value is null)
            {
                _tags.Remove(key);
            }
            else
            {
                _tags[key] = value;
            }
        }
    }

    /// <summary>Sets multiple tags on this scope.</summary>
    public void SetTags(IEnumerable<KeyValuePair<string, string>> tags)
    {
        if (tags is null)
        {
            return;
        }

        lock (_lock)
        {
            foreach (var tag in tags)
            {
                if (string.IsNullOrEmpty(tag.Key))
                {
                    continue;
                }

                if (tag.Value is null)
                {
                    _tags.Remove(tag.Key);
                }
                else
                {
                    _tags[tag.Key] = tag.Value;
                }
            }
        }
    }

    /// <summary>Removes a tag from this scope.</summary>
    public void RemoveTag(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_lock)
        {
            _tags.Remove(key);
        }
    }

    /// <summary>Sets a structured context entry on this scope, or removes it when <paramref name="value"/> is <c>null</c>.</summary>
    public void SetContext(string name, object? value)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (_lock)
        {
            if (value is null)
            {
                _contexts.Remove(name);
            }
            else
            {
                _contexts[name] = value;
            }
        }
    }

    /// <summary>Removes a structured context entry from this scope.</summary>
    public void RemoveContext(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (_lock)
        {
            _contexts.Remove(name);
        }
    }

    /// <summary>Sets an extra value on this scope.</summary>
    public void SetExtra(string key, object? value)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_lock)
        {
            _extra[key] = value;
        }
    }

    /// <summary>Removes an extra value from this scope.</summary>
    public void RemoveExtra(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        lock (_lock)
        {
            _extra.Remove(key);
        }
    }

    /// <summary>Appends a breadcrumb to this scope's ring buffer.</summary>
    public void AddBreadcrumb(MonitorioBreadcrumb breadcrumb)
    {
        if (breadcrumb is null)
        {
            return;
        }

        var copy = breadcrumb.Clone();
        lock (_lock)
        {
            var max = _maxBreadcrumbs();
            if (max <= 0)
            {
                _breadcrumbs.Clear();
                return;
            }

            while (_breadcrumbs.Count >= max)
            {
                _breadcrumbs.Dequeue();
            }

            _breadcrumbs.Enqueue(copy);
        }
    }

    /// <summary>Appends a breadcrumb to this scope's ring buffer.</summary>
    public void AddBreadcrumb(
        string message,
        string? category = null,
        BreadcrumbLevel level = BreadcrumbLevel.Info,
        IDictionary<string, string>? data = null,
        string? type = null) =>
        AddBreadcrumb(new MonitorioBreadcrumb(message, category, level, data, type));

    /// <summary>Removes all breadcrumbs from this scope.</summary>
    public void ClearBreadcrumbs()
    {
        lock (_lock)
        {
            _breadcrumbs.Clear();
        }
    }

    /// <summary>Clears every field on this scope.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _user = null;
            _request = null;
            _transaction = null;
            _level = null;
            _fingerprint = null;
            _tags.Clear();
            _contexts.Clear();
            _extra.Clear();
            _breadcrumbs.Clear();
            _evaluators.Clear();
        }
    }

    internal void AddEvaluator(Action<MonitorioScope> evaluator)
    {
        if (evaluator is null)
        {
            return;
        }

        lock (_lock)
        {
            _evaluators.Add(evaluator);
        }
    }

    internal MonitorioScope Clone(bool includeEvaluators = true)
    {
        var copy = new MonitorioScope(_maxBreadcrumbs);
        lock (_lock)
        {
            CopyFieldsLocked(copy, includeEvaluators);
        }

        return copy;
    }

    internal ScopeSnapshot Snapshot()
    {
        MonitorioScope? evaluated = null;
        List<Action<MonitorioScope>>? evaluators = null;

        lock (_lock)
        {
            if (_evaluators.Count == 0)
            {
                return TakeSnapshotLocked();
            }

            evaluators = new List<Action<MonitorioScope>>(_evaluators);
            evaluated = new MonitorioScope(_maxBreadcrumbs);
            CopyFieldsLocked(evaluated, includeEvaluators: false);
        }

        for (var i = 0; i < evaluators.Count; i++)
        {
            try
            {
                evaluators[i](evaluated);
            }
            catch (Exception)
            {
            }
        }

        return evaluated.TakeSnapshotLocked();
    }

    private void CopyFieldsLocked(MonitorioScope copy, bool includeEvaluators)
    {
        copy._user = _user?.Clone();
        copy._request = _request?.Clone();
        copy._transaction = _transaction;
        copy._level = _level;
        copy._fingerprint = _fingerprint is null ? null : (string[])_fingerprint.Clone();
        foreach (var tag in _tags)
        {
            copy._tags[tag.Key] = tag.Value;
        }

        foreach (var context in _contexts)
        {
            copy._contexts[context.Key] = context.Value;
        }

        foreach (var extra in _extra)
        {
            copy._extra[extra.Key] = extra.Value;
        }

        // The breadcrumbs in the queue are this scope's private copies: AddBreadcrumb copies on the
        // way in, and Breadcrumbs and the snapshot copy on the way out. Nothing changes one after
        // it is stored, so the new scope shares them. Only the queue itself is new.
        if (_breadcrumbs.Count > 0)
        {
            copy._breadcrumbs = new Queue<MonitorioBreadcrumb>(_breadcrumbs);
        }

        if (includeEvaluators)
        {
            copy._evaluators.AddRange(_evaluators);
        }
    }

    private ScopeSnapshot TakeSnapshotLocked()
    {
        var max = _maxBreadcrumbs();
        var crumbs = new List<MonitorioBreadcrumb>();
        if (max > 0 && _breadcrumbs.Count > 0)
        {
            var skip = Math.Max(0, _breadcrumbs.Count - max);
            var index = 0;
            foreach (var crumb in _breadcrumbs)
            {
                if (index++ >= skip)
                {
                    crumbs.Add(crumb.Clone());
                }
            }
        }

        return new ScopeSnapshot(
            _user?.Clone(),
            _request?.Clone(),
            _transaction,
            _level,
            _fingerprint is null ? null : (string[])_fingerprint.Clone(),
            new Dictionary<string, string>(_tags),
            new Dictionary<string, object?>(_contexts),
            new Dictionary<string, object?>(_extra),
            crumbs);
    }

    internal sealed class ScopeSnapshot
    {
        public ScopeSnapshot(
            MonitorioUser? user,
            MonitorioRequest? request,
            string? transaction,
            CaptureLevel? level,
            string[]? fingerprint,
            Dictionary<string, string> tags,
            Dictionary<string, object?> contexts,
            Dictionary<string, object?> extra,
            List<MonitorioBreadcrumb> breadcrumbs)
        {
            User = user;
            Request = request;
            Transaction = transaction;
            Level = level;
            Fingerprint = fingerprint;
            Tags = tags;
            Contexts = contexts;
            Extra = extra;
            Breadcrumbs = breadcrumbs;
        }

        public MonitorioUser? User { get; }

        public MonitorioRequest? Request { get; }

        public string? Transaction { get; }

        public CaptureLevel? Level { get; }

        public string[]? Fingerprint { get; }

        public Dictionary<string, string> Tags { get; }

        public Dictionary<string, object?> Contexts { get; }

        public Dictionary<string, object?> Extra { get; }

        public List<MonitorioBreadcrumb> Breadcrumbs { get; }
    }
}
