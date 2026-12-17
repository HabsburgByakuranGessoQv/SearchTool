using Search.Contracts;

namespace Search.Application;

/// <summary>A bounded UTF-16 source span; never a claim that an unsupported expression was converted.</summary>
internal sealed class ReferenceExpressionDiagnostic(string message, int offset, int length, Exception? inner = null,
    RuleTextDiagnosticCode? code = null)
    : ArgumentException(message, inner)
{
    internal int Offset { get; } = offset;
    internal int Length { get; } = length;
    private RuleTextDiagnosticCode? Code { get; } = code;

    internal static ReferenceWordListIssue Issue(int line, ArgumentException error, bool includeDiagnostics = false) => error is ReferenceExpressionDiagnostic position
        ? new(line, error.Message) { Column = position.Offset + 1, SpanLength = position.Length, Code = includeDiagnostics ? position.Code : null }
        : new(line, error.Message);
}
