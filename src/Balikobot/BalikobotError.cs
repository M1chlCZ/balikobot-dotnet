namespace Balikobot;

/// <summary>Classifies a <see cref="BalikobotException"/> so callers can react to it.</summary>
public enum BalikobotError
{
    /// <summary>The arguments were rejected locally before any network call.</summary>
    InvalidRequest,
    /// <summary>The provider permanently rejected the request or the supplied data.</summary>
    Rejected,
    /// <summary>The provider is temporarily unavailable or the request never left the client.</summary>
    Unavailable,
    /// <summary>The provider has no data yet for the requested resource.</summary>
    NotFound,
    /// <summary>A mutating call has an unknown outcome; reconcile before any retry.</summary>
    Ambiguous,
    /// <summary>The carrier reported an error during ADD, so the package may exist; reconcile before any retry.</summary>
    CarrierOutage,
    /// <summary>The provider answer violates the protocol.</summary>
    InvalidResponse,
    /// <summary>The client configuration is invalid.</summary>
    Config,
    /// <summary>A typed code value is malformed.</summary>
    InvalidCode,
    /// <summary>The destination stream failed during a streaming label download and owns the partial output.</summary>
    Write,
}
