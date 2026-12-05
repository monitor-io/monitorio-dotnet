using System;

namespace Cronitor;

/// <summary>Base class for every exception raised by the Cronitor library.</summary>
public class CronitorException : Exception
{
    /// <summary>Creates the exception.</summary>
    public CronitorException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    public CronitorException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The requested monitor does not exist (HTTP 404).</summary>
public class MonitorNotFoundException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public MonitorNotFoundException(string message)
        : base(message)
    {
    }
}

/// <summary>The requested Error App does not exist (HTTP 404).</summary>
public class ErrorAppNotFoundException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public ErrorAppNotFoundException(string message)
        : base(message)
    {
    }
}

/// <summary>The requested error group or error event does not exist (HTTP 404).</summary>
public class ErrorGroupNotFoundException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public ErrorGroupNotFoundException(string message)
        : base(message)
    {
    }
}

/// <summary>The YAML config file is missing or could not be processed.</summary>
public class ConfigValidationException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public ConfigValidationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    public ConfigValidationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The API rejected the submitted monitors or attributes (HTTP 400).</summary>
public class ApiValidationException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public ApiValidationException(string message)
        : base(message)
    {
    }
}

/// <summary>No API key is configured for a call that requires one.</summary>
public class AuthenticationException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public AuthenticationException(string message)
        : base(message)
    {
    }
}

/// <summary>The Monitor API returned an unexpected response.</summary>
public class CronitorApiException : CronitorException
{
    /// <summary>Creates the exception.</summary>
    public CronitorApiException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception carrying the HTTP status code.</summary>
    public CronitorApiException(string message, int statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>HTTP status code of the failed response, when known.</summary>
    public int? StatusCode { get; }
}
