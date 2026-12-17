namespace Search.Contracts;

public static class McpIdentity
{
    public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 128 && !value.Any(char.IsControl) && PreviewLayoutContract.WellFormed(value);
}
