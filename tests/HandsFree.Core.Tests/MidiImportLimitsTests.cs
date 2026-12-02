using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Storage;
using Xunit;

namespace HandsFree.Core.Tests;

public sealed class MidiImportLimitsTests : IDisposable
{
    private readonly string _scratchDir;

    public MidiImportLimitsTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_limits",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchDir))
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
    }

    [Fact]
    public void MidiImportLimits_Validate_RejectsNonPositiveBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiFileImporter(new MidiImportLimits { MaxFileSizeBytes = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiFileImporter(new MidiImportLimits { MaxFileSizeBytes = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiFileImporter(new MidiImportLimits { MaxTrackEventCount = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiFileImporter(new MidiImportLimits { MaxNoteCount = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MidiFileImporter(new MidiImportLimits { MaxTrackCount = 0 }));
    }

    [Fact]
    public void Import_OversizedFileBytes_ReturnsFailureWithoutThrowing()
    {
        var importer = new MidiFileImporter(new MidiImportLimits { MaxFileSizeBytes = 1024 });
        string oversizedPath = WriteDenseNotePairsSmf("over_1kb.mid", notePairs: 256);

        SongImportResult result = importer.Import(oversizedPath);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("too large", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_NonSeekableStreamExceedingMaxFileSize_ReturnsFailureWithoutThrowing()
    {
        var importer = new MidiFileImporter(new MidiImportLimits { MaxFileSizeBytes = 512 });
        string path = WriteDenseNotePairsSmf("stream_over_512b.mid", notePairs: 128);
        byte[] bytes = File.ReadAllBytes(path);
        using var stream = new NonSeekableReadStream(bytes);

        SongImportResult result = importer.Import(stream, "OversizedStream");

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("too large", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_Dense200kNotePairFile_RejectedCleanlyByDefaultLimitsBeforeOom()
    {
        // Reproduces the Challenger 1.53 MiB (200,000 note pairs / ~400,001 track events) OOM payload.
        string path = WriteDenseNotePairsSmf("dense_200k_pairs.mid", notePairs: 200_000);
        long fileSize = new FileInfo(path).Length;
        Assert.InRange(fileSize, 1_500_000L, MidiImportLimits.DefaultMaxFileSizeBytes);

        var importer = new MidiFileImporter();
        SongImportResult result = importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("event", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_FileExceedingDefault2MiBFileSizeCap_RejectedCleanly()
    {
        // 300,000 note pairs (~2.29 MiB) exceeds DefaultMaxFileSizeBytes (2 MiB) up front.
        string path = WriteDenseNotePairsSmf("dense_300k_pairs.mid", notePairs: 300_000);
        Assert.True(new FileInfo(path).Length > MidiImportLimits.DefaultMaxFileSizeBytes);

        var importer = new MidiFileImporter();
        SongImportResult result = importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("too large", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_TooManyTracks_RejectedBeforeDryWetMidiAllocation()
    {
        var importer = new MidiFileImporter(new MidiImportLimits { MaxTrackCount = 4 });
        string path = WriteMultiTrackStubSmf("too_many_tracks.mid", trackCount: 6);

        SongImportResult result = importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("track", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_ExceedingMaxNoteCount_RejectedCleanly()
    {
        var importer = new MidiFileImporter(new MidiImportLimits { MaxNoteCount = 5, MaxTrackEventCount = 100 });
        string path = WriteDenseNotePairsSmf("ten_notes.mid", notePairs: 10);

        SongImportResult result = importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("notes", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_ValidSamplesAndBenchmarkSyntheticDenseFixture_SucceedUnderDefaultLimits()
    {
        var importer = new MidiFileImporter();
        string repoRoot = TestRepoPaths.GetRepoRoot();

        string[] validFiles =
        [
            Path.Combine(repoRoot, "samples", "c_major_scale.mid"),
            Path.Combine(repoRoot, "samples", "simple_two_hands.mid"),
            Path.Combine(repoRoot, "samples", "tempo_and_meter_changes.mid"),
            Path.Combine(repoRoot, "benchmarks", "generated", "synthetic_dense_240bars.mid")
        ];

        foreach (string file in validFiles)
        {
            Assert.True(File.Exists(file), $"Expected repository MIDI fixture to exist: {file}");
            SongImportResult result = importer.Import(file);
            Assert.True(result.IsSuccess, $"Expected '{Path.GetFileName(file)}' to import cleanly, got: {result.ErrorMessage}");
            Assert.NotNull(result.Song);
            Assert.NotEmpty(result.Song.Notes);
        }
    }

    [Fact]
    public void LibraryService_ImportFiles_EightBy320KbBatch_SucceedsSequentiallyWithoutOom()
    {
        // Reproduces the Challenger 8 x 320 KB (40,000 note pairs each) batch import scenario.
        string sourceDir = Path.Combine(_scratchDir, "batch_src");
        string libraryDir = Path.Combine(_scratchDir, "batch_lib");
        Directory.CreateDirectory(sourceDir);

        var paths = new List<string>(8);
        for (int i = 0; i < 8; i++)
        {
            string filePath = WriteDenseNotePairsSmf(Path.Combine("batch_src", $"batch_{i}.mid"), notePairs: 40_000);
            paths.Add(filePath);
        }

        var library = new LibraryService(libraryDir);
        IReadOnlyList<SongImportResult> results = library.ImportFiles(paths);

        Assert.Equal(8, results.Count);
        for (int i = 0; i < results.Count; i++)
        {
            Assert.True(results[i].IsSuccess, $"Batch file #{i} failed: {results[i].ErrorMessage}");
            Assert.NotNull(results[i].Song);
            Assert.Equal(40_000, results[i].Song!.Notes.Count);
        }

        Assert.Equal(8, library.GetAll().Count);
        Assert.Empty(Directory.GetFiles(libraryDir, "*.tmp"));
    }

    private string WriteDenseNotePairsSmf(string relativeName, int notePairs)
    {
        string path = Path.Combine(_scratchDir, relativeName);
        int trackBodyLength = (notePairs * 8) + 4;

        using var fs = File.Create(path);
        WriteHeader(fs, format: 0, trackCount: 1, ppqn: 480);
        WriteTrackHeader(fs, trackBodyLength);

        byte[] chunkBuffer = new byte[Math.Min(notePairs, 4096) * 8];
        int remaining = notePairs;
        while (remaining > 0)
        {
            int batch = Math.Min(remaining, chunkBuffer.Length / 8);
            int offset = 0;
            for (int i = 0; i < batch; i++)
            {
                byte pitch = (byte)(48 + ((notePairs - remaining + i) % 36));
                chunkBuffer[offset++] = 0x00;
                chunkBuffer[offset++] = 0x90;
                chunkBuffer[offset++] = pitch;
                chunkBuffer[offset++] = 0x50;
                chunkBuffer[offset++] = 0x01;
                chunkBuffer[offset++] = 0x80;
                chunkBuffer[offset++] = pitch;
                chunkBuffer[offset++] = 0x00;
            }

            fs.Write(chunkBuffer, 0, batch * 8);
            remaining -= batch;
        }

        fs.Write([0x00, 0xFF, 0x2F, 0x00]);
        return path;
    }

    private string WriteMultiTrackStubSmf(string relativeName, int trackCount)
    {
        string path = Path.Combine(_scratchDir, relativeName);
        byte[] oneNoteTrack =
        [
            0x00, 0x90, 0x3C, 0x50,
            0x60, 0x80, 0x3C, 0x00,
            0x00, 0xFF, 0x2F, 0x00
        ];

        using var fs = File.Create(path);
        WriteHeader(fs, format: 1, trackCount: (short)trackCount, ppqn: 480);
        for (int t = 0; t < trackCount; t++)
        {
            WriteTrackHeader(fs, oneNoteTrack.Length);
            fs.Write(oneNoteTrack);
        }

        return path;
    }

    private static void WriteHeader(FileStream fs, short format, short trackCount, short ppqn)
    {
        Span<byte> header = stackalloc byte[14];
        "MThd"u8.CopyTo(header);
        WriteBigEndianInt32(header[4..8], 6);
        WriteBigEndianInt16(header[8..10], format);
        WriteBigEndianInt16(header[10..12], trackCount);
        WriteBigEndianInt16(header[12..14], ppqn);
        fs.Write(header);
    }

    private static void WriteTrackHeader(FileStream fs, int trackLength)
    {
        Span<byte> header = stackalloc byte[8];
        "MTrk"u8.CopyTo(header);
        WriteBigEndianInt32(header[4..8], trackLength);
        fs.Write(header);
    }

    private static void WriteBigEndianInt32(Span<byte> dest, int value)
    {
        dest[0] = (byte)((value >> 24) & 0xFF);
        dest[1] = (byte)((value >> 16) & 0xFF);
        dest[2] = (byte)((value >> 8) & 0xFF);
        dest[3] = (byte)(value & 0xFF);
    }

    private static void WriteBigEndianInt16(Span<byte> dest, short value)
    {
        dest[0] = (byte)((value >> 8) & 0xFF);
        dest[1] = (byte)(value & 0xFF);
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(count, remaining);
            Buffer.BlockCopy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
