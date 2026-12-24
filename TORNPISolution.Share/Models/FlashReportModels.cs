namespace TORNPISolution.Share.Models
{
    /// <summary>烧录 PDF 报告里的一路一段：结果来自卡片上落定的段快照</summary>
    public sealed record FlashActionReport(
        FlashAction Action,
        FlashStage Stage,
        string Port,
        double ElapsedSeconds,
        string Detail,
        IReadOnlyList<string> RawLog);

    /// <summary>烧录 PDF 报告里的一个通道：本轮参与的各段结果</summary>
    public sealed record FlashChannelReport(
        int Channel,
        string Name,
        string Barcode,
        IReadOnlyList<FlashActionReport> Actions);

    /// <summary>烧录 PDF 报告：一整轮的输入（轮次、模式、各通道）</summary>
    public sealed record FlashRoundReport(
        string RoundId,
        DateTime StartedAt,
        DateTime FinishedAt,
        string ModeText,
        string SoftwareVersion,
        IReadOnlyList<FlashChannelReport> Channels);
}
