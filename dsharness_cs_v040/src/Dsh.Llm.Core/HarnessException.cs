namespace Dsh.Llm.Core;

public class HarnessException(string message, string code, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}
