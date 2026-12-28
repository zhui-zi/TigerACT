using TigerACT.Infrastructure.Resources;

namespace TigerACT.Plugin;

internal sealed record ExtensionStatus(string Stage, ResourcePackDownloadProgress? Transfer = null, string? Error = null)
{
    internal string Detail => Transfer is { } transfer
        ? $"{Stage}  {transfer.Percent}%   {transfer.BytesReceived / 1048576d:0.00} / {transfer.TotalBytes / 1048576d:0.00} MB"
        : Error ?? Stage;
}

internal sealed class ExtensionOperation
{
    internal volatile ExtensionStatus Status = new("检查中");
    internal string? UpdateWarning { get; set; }
    internal void Set(string stage) => Status = new(stage);

    internal IProgress<ResourcePackDownloadProgress> TrackFile(long offset = 0, long total = 0)
        => new TransferProgress(this, offset, total);

    private sealed class TransferProgress(ExtensionOperation owner, long offset, long total)
        : IProgress<ResourcePackDownloadProgress>
    {
        public void Report(ResourcePackDownloadProgress value)
        {
            var stage = value.Phase switch
            {
                DownloadPhase.Connecting => "连接中",
                DownloadPhase.Retrying => "重试中",
                DownloadPhase.Verifying => "校验中",
                _ => "下载中",
            };
            owner.Status = new(stage, value with
            {
                BytesReceived = offset + value.BytesReceived,
                TotalBytes = total > 0 ? total : value.TotalBytes,
            });
        }
    }
}
