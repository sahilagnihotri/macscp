namespace MacSCP.Core;

public enum ErrorKind
{
    ConnectionFailed, HandshakeFailed, HostKeyRejected, HostKeyChanged, AuthenticationFailed,
    /// <summary>The user was asked for something and would rather not. No reason to show an error.</summary>
    LoginCancelled,
    NotConnected, AlreadyConnected, NoSuchFile, PermissionDenied, AlreadyExists,
    /// <summary>The server refused with another SFTP status.</summary>
    Sftp,
    /// <summary>The connection broke or timed out after it was established.</summary>
    Ssh,
    /// <summary>Something on this PC, or a rule of this app, stopped the operation.</summary>
    Local,
}

/// <summary>The one error type that both panes, the queue and the UI handle.</summary>
public sealed class MacScpException(ErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public ErrorKind Kind { get; } = kind;

    public static MacScpException NoSuchFile(string path) => new(ErrorKind.NoSuchFile, $"{path} does not exist");
    public static MacScpException PermissionDenied(string path) => new(ErrorKind.PermissionDenied, $"Permission denied: {path}");
    public static MacScpException AlreadyExists(string path) => new(ErrorKind.AlreadyExists, $"{path} already exists");
    public static MacScpException Local(string message, Exception? inner = null) => new(ErrorKind.Local, message, inner);
}
