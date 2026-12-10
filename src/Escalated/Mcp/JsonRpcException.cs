namespace Escalated.Mcp;

/// <summary>
/// A JSON-RPC 2.0 error answered in place of a result: an unknown method or tool, or params the
/// method cannot use. Tool failures are not this: they are results with <c>isError</c>, so the
/// model can read them and try again.
/// </summary>
public sealed class JsonRpcException : Exception
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    public JsonRpcException(int code, string message, object? data = null)
        : base(message)
    {
        Code = code;
        ErrorData = data;
    }

    public int Code { get; }

    /// <summary>The error's <c>data</c> member, when there is one.</summary>
    public object? ErrorData { get; }

    public Dictionary<string, object?> ToError()
    {
        var error = new Dictionary<string, object?> { ["code"] = Code, ["message"] = Message };
        if (ErrorData is not null)
        {
            error["data"] = ErrorData;
        }

        return error;
    }
}

/// <summary>A tool failure the model reads as an <c>isError</c> result.</summary>
public sealed class ToolException : Exception
{
    public ToolException(string message)
        : base(message)
    {
    }
}
