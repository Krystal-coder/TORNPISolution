using TORNPISolution.Share.Models;

namespace TORNPISolution.Interface
{
    public interface IFlashingBarcodeService
    {
        Task<IReadOnlyList<BarcodeScanResult>> ScanAsync(
            IReadOnlyList<int> channels,
            CancellationToken ct = default);
    }
}
