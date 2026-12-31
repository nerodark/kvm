namespace Kvm.Infrastructure;

/// <summary>Equivalent of the Crystal <c>{success: Bool, message: String}</c> tuples.</summary>
public readonly record struct OpResult(bool Success, string Message)
{
    public static OpResult Ok(string message) => new(true, message);
    public static OpResult Fail(string message) => new(false, message);
}
