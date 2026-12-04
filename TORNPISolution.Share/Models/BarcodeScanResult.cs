namespace TORNPISolution.Share.Models
{
    public readonly record struct BarcodeScanResult(
        int Channel,
        string ReaderName,
        string? Barcode = null,
        string? Error = null);
}
