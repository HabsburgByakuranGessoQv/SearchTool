using Search.Contracts;

namespace Search.Client;

public sealed partial class SearchClient
{
    public async Task<BodyIndexQueryResult> QueryBodyIndexesAsync(BodyIndexQueryCommand command, CancellationToken token = default)
    {
        command = BodyIndexQueryContract.Copy(command);
        var result = await CallAsync<BodyIndexQueryResult>("bodyIndexQuery", command, token).ConfigureAwait(false);
        try { BodyIndexQueryContract.Validate(result); }
        catch (ArgumentException error) { throw new InvalidDataException("输入预查返回无法确认的结果。", error); }
        if (result.RequestId != command.RequestId) throw new InvalidDataException("输入预查回应与本次输入不一致。");
        return result;
    }
}

