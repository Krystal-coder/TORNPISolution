using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using TORNPISolution.Share.Models;

namespace TORNPISolution.Models
{
    /// <summary>自动存盘：5 秒一批追加写入会话 CSV（参考 WaveformRecorder 口径）。</summary>
    public sealed class EcgWaveformRecorder
    {
        public sealed record Batch(string Path, double Rate, bool Processed, List<EcgSample> Adc, List<EcgSample> Wave);

        private readonly Channel<Batch> _queue = Channel.CreateBounded<Batch>(16);
        private readonly Task _writer;
        private string? _error;

        public EcgWaveformRecorder() => _writer = Task.Run(WriteAsync);

        public string? Error => Volatile.Read(ref _error);

        public bool TryWrite(Batch batch) => Error == null && _queue.Writer.TryWrite(batch);

        public Task CompleteAsync()
        {
            _queue.Writer.TryComplete();
            return _writer;
        }

        private async Task WriteAsync()
        {
            try
            {
                await foreach (var batch in _queue.Reader.ReadAllAsync())
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(batch.Path)!);
                    using var stream = new FileStream(batch.Path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    bool writeHeader = stream.Length == 0;
                    using var output = new StreamWriter(stream);
                    if (writeHeader)
                    {
                        output.WriteLine(FormattableString.Invariant($"#采样率={batch.Rate:F0}"));
                        output.WriteLine(TORNPISolution.Service.EcgCaptureCsvWriter.Header(5, batch.Processed));
                    }
                    TORNPISolution.Service.EcgCaptureCsvWriter.WriteRows(output, 5, batch.Adc, batch.Wave, batch.Rate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _error, ex.Message);
                _queue.Writer.TryComplete();
                while (_queue.Reader.TryRead(out _)) { }
            }
        }
    }
}
