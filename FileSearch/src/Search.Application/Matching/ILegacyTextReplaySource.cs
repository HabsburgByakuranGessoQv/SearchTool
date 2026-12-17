namespace Search.Application;

// A replay is provisional until the full read has been checked against its original source.
public interface ILegacyTextReplaySource
{
    bool CanReplayLegacyText { get; }
    Task<ContentReadSession?> OpenLegacyTextReplayAsync(CancellationToken cancellationToken);
    bool ConfirmLegacyTextReplay(ContentReadSession replay);
}

internal sealed class LegacyTextReplayUnconfirmedException() : IOException("正文重读结果无法确认，请重新检查。");
