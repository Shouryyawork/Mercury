using System.Diagnostics;
using System.IO;
using System.Text;

namespace Foldwell.Audio;

// The staging file is already a WAV. Only the two RIFF length fields need to be
// repaired after a process crash, using the actual count of complete PCM frames.
internal sealed class PcmWave : IDisposable
{
    public const int SampleRate = 16_000;
    public const long MaximumBytes = 2_000_000_000;
    private const long FreeSpaceReserve = 64L * 1024 * 1024;
    private const int HeaderSize = 44;
    private readonly FileStream stream;
    private readonly Stopwatch checkpoint = Stopwatch.StartNew();
    private readonly Stopwatch diskProbe = Stopwatch.StartNew();
    private readonly DriveInfo drive;
    private long bytes;

    public PcmWave(string path)
    {
        drive = new DriveInfo(Path.GetPathRoot(path)!);
        RequireFreeSpace();
        stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try { Checkpoint(); }
        catch { stream.Dispose(); throw; }
    }

    public long Frames => bytes / 2;

    public void Append(byte[] buffer, int count, int offset = 0)
    {
        if (diskProbe.ElapsedMilliseconds >= 10_000)
            RequireFreeSpace();
        count -= count % 2;
        if (bytes + count > MaximumBytes)
            throw new IOException("The WAV size limit was reached. Start another recording to continue.");
        stream.Write(buffer, offset, count);
        bytes += count;
        if (checkpoint.ElapsedMilliseconds >= 2000)
            Checkpoint();
    }

    private void RequireFreeSpace()
    {
        if (drive.AvailableFreeSpace < FreeSpaceReserve)
            throw new IOException("The workspace drive has less than 64 MiB free. Free up space or choose another workspace drive.");
        diskProbe.Restart();
    }

    public void Checkpoint()
    {
        WriteHeader(stream, bytes, SampleRate);
        stream.Position = HeaderSize + bytes;
        stream.Flush(flushToDisk: true);
        checkpoint.Restart();
    }

    public void Dispose()
    {
        try { Checkpoint(); }
        finally { stream.Dispose(); }
    }

    public static long Repair(string path, int sampleRate)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var bytes = Math.Max(0, file.Length - HeaderSize);
        bytes -= bytes % 2;
        if (bytes > MaximumBytes || sampleRate <= 0 || sampleRate > 192_000)
            throw new InvalidDataException("The interrupted WAV has an unsupported size or format.");
        WriteHeader(file, bytes, sampleRate);
        file.SetLength(HeaderSize + bytes);
        file.Flush(flushToDisk: true);
        return bytes / 2;
    }

    private static void WriteHeader(Stream stream, long bytes, int sampleRate)
    {
        stream.Position = 0;
        using var header = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        header.Write("RIFF"u8);
        header.Write(checked((int)bytes + 36));
        header.Write("WAVEfmt "u8);
        header.Write(16);
        header.Write((short)1);
        header.Write((short)1);
        header.Write(sampleRate);
        header.Write(sampleRate * 2);
        header.Write((short)2);
        header.Write((short)16);
        header.Write("data"u8);
        header.Write(checked((int)bytes));
    }
}
