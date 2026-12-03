using System.Text;
using Refund.Utils.Star;

namespace Refund.Tests.Utils;

/// <summary>Streaming a STAR loop's rows to several destinations, as the pca3d export does.</summary>
public sealed class StreamingStarSplitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay star split " + Guid.NewGuid().ToString("N"));

    public StreamingStarSplitTests() => Directory.CreateDirectory(_root);

    private string Write(string text)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".star");
        File.WriteAllText(path, text);
        return path;
    }

    private const string Table = """
        # version 30001

        data_general

        _rlnTomoSubTomosAre2DStacks    1

        data_optics

        loop_
        _rlnOpticsGroup #1
        _rlnOpticsGroupName #2
        1 opticsGroup1
        # a comment kept with its block

        data_particles

        loop_
        _rlnImageName #1
        _rlnClassNumber #2
        _bmPca3dLatent001 #3
        _rlnMicrographName #4
        000001@a.mrcs 1 0.5 m1.mrc
        '000002@stack two.mrcs' 2 -0.25 "m 2.mrc"
        000003@a.mrcs 3 1.75 m3.mrc
        000004@a.mrcs 4 -1.5
        ;text value
        on two lines
        ;
        """;

    private static (string[] Outputs, long[] Rows) Split(StreamingStar star, StreamingStar.Block block, IReadOnlyList<int> columns,
        StreamingStar.StarRowRoute route, int destinations = 2)
    {
        var streams = Enumerable.Range(0, destinations).Select(_ => new MemoryStream()).ToArray();
        star.SplitRows(block, streams, columns, route, CancellationToken.None);
        return (streams.Select(s => Encoding.UTF8.GetString(s.ToArray())).ToArray(), []);
    }

    [Fact]
    public void RowsAreRoutedSkippedAndRewrittenTokenForToken()
    {
        var star = new StreamingStar(Write(Table), CancellationToken.None);
        var block = star.FindBlock("particles");
        Assert.Equal(4, block.RowCount);
        var seen = new List<string>();
        var (outputs, _) = Split(star, block, [0, 1, 3, -1], (row, values) =>
        {
            seen.Add(Encoding.UTF8.GetString(values.Value(0)));
            Assert.Equal(4, values.ColumnCount);
            double latent = double.Parse(Encoding.UTF8.GetString(values.Value(2)), System.Globalization.CultureInfo.InvariantCulture);
            values.SetAppended(Encoding.UTF8.GetBytes(latent > 0 ? "up" : "down"));
            if (row == 2) return -1;
            if (latent > 0)
            {
                values.Replace(1, "9"u8);
                return 0;
            }
            return 1;
        });
        // Value strips the quotes; Raw keeps them.
        Assert.Equal(new[] { "000001@a.mrcs", "000002@stack two.mrcs", "000003@a.mrcs", "000004@a.mrcs" }, seen);
        Assert.Equal("000001@a.mrcs 9 m1.mrc up\n", outputs[0]);
        Assert.Equal("'000002@stack two.mrcs' 2 \"m 2.mrc\" down\n000004@a.mrcs 4\n;text value\non two lines\n;\ndown\n", outputs[1]);
    }

    [Fact]
    public void BlocksAreCopiedByteForByteAndHeadersWritten()
    {
        string path = Write(Table);
        var star = new StreamingStar(path, CancellationToken.None);
        using var copy = new MemoryStream();
        foreach (var block in star.Blocks.Where(b => b.Name != "particles"))
            star.CopyBlock(block, copy, CancellationToken.None);
        StreamingStar.WriteLoopHeader(copy, "particles", ["rlnImageName", "rlnClassNumber"]);
        string text = File.ReadAllText(path);
        string expected = text[text.IndexOf("data_general", StringComparison.Ordinal)..text.IndexOf("data_particles", StringComparison.Ordinal)] +
                          "\ndata_particles\n\nloop_\n_rlnImageName #1\n_rlnClassNumber #2\n";
        Assert.Equal(expected, Encoding.UTF8.GetString(copy.ToArray()));

        // The last block is copied to the end of the file, and the copy ends with a line break.
        string last = Write("data_optics\n\nloop_\n_rlnOpticsGroup #1\n1\n\ndata_extra\n_rlnValue 3");
        var tail = new StreamingStar(last, CancellationToken.None);
        using var extra = new MemoryStream();
        tail.CopyBlock(tail.FindBlock("extra"), extra, CancellationToken.None);
        Assert.Equal("data_extra\n_rlnValue 3\n", Encoding.UTF8.GetString(extra.ToArray()));
        Assert.Throws<ArgumentException>(() => tail.CopyBlock(star.FindBlock("optics"), extra, CancellationToken.None));
    }

    [Fact]
    public void BareSemicolonsAreQuotedAndBadRoutesRefused()
    {
        var star = new StreamingStar(Write("data_particles\n\nloop_\n_rlnA #1\n_rlnB #2\na ;b\n"), CancellationToken.None);
        var block = star.FindBlock("particles");
        var (outputs, _) = Split(star, block, [1, 0], (_, _) => 0, destinations: 1);
        Assert.Equal("';b' a\n", outputs[0]);
        Assert.Throws<InvalidOperationException>(() => Split(star, block, [0], (_, _) => 1, destinations: 1));
        Assert.Throws<InvalidOperationException>(() => Split(star, block, [-1], (_, _) => 0, destinations: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Split(star, block, [2], (_, _) => 0, destinations: 1));
        Assert.Throws<ArgumentException>(() => Split(star, block, [0], (_, values) => { values.Replace(0, ""u8); return 0; }, destinations: 1));
    }

    [Fact]
    public void AFileThatLostRowsAfterIndexingFails()
    {
        string path = Write("data_particles\n\nloop_\n_rlnA #1\n_rlnB #2\n1 2\n3 4\n5 6\n");
        var star = new StreamingStar(path, CancellationToken.None);
        File.WriteAllText(path, "data_particles\n\nloop_\n_rlnA #1\n_rlnB #2\n1 2\n3 4\n");
        var failure = Assert.Throws<InvalidDataException>(() => Split(star, star.FindBlock("particles"), [0, 1], (_, _) => 0, destinations: 1));
        Assert.Contains("row 3 is incomplete", failure.Message);
        Assert.Throws<IOException>(star.EnsureUnchanged);
    }

    [Fact]
    public void RowsCostNoAllocations()
    {
        const int rows = 100_000;
        string path = Path.Combine(_root, "large.star");
        using (var writer = new StreamWriter(path))
        {
            writer.Write("data_particles\n\nloop_\n_rlnImageName #1\n_rlnClassNumber #2\n_rlnAngleRot #3\n_bmPca3dValid #4\n");
            for (int r = 0; r < rows; r++)
                writer.Write(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r + 1:D6}@stacks/particles.mrcs {r % 5} {r * 0.25} 1\n"));
        }
        var star = new StreamingStar(path, CancellationToken.None);
        var block = star.FindBlock("particles");
        byte[] cls = "7"u8.ToArray();
        int Route(long row, StarRowBuffer values)
        {
            if (row % 3 == 2) return -1;
            values.Replace(1, cls);
            return (int)(row % 2);
        }
        StreamingStar.StarRowRoute route = Route;
        var destinations = new[] { Stream.Null, Stream.Null };
        int[] columns = [0, 1, 2];
        star.SplitRows(block, destinations, columns, route, CancellationToken.None); // Warm-up.
        long before = GC.GetAllocatedBytesForCurrentThread();
        star.SplitRows(block, destinations, columns, route, CancellationToken.None);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 64L * rows, $"{allocated:N0} bytes for {rows:N0} rows");
        Assert.True(allocated < 1024 * 1024, $"{allocated:N0} bytes for {rows:N0} rows");
    }

    [Fact]
    public void RowsFanOutToSeveralRowsWithRestoredTokens()
    {
        var star = new StreamingStar(Write(Table), CancellationToken.None);
        var block = star.FindBlock("particles");
        var streams = new[] { new MemoryStream(), new MemoryStream() };
        // Destination 0: image, class, two appended columns; destination 1: the source columns but the latent.
        star.FanOutRows(block, streams, [[0, 1, -1, -2], [0, 1, 3]], (row, values, sink) =>
        {
            if (row == 1)
            {
                sink.Emit(1);
                return;
            }
            for (int copy = 0; copy < 3; copy++)
            {
                values.RestoreAll();
                if (copy > 0)
                    values.Replace(1, Encoding.UTF8.GetBytes($"{copy}{copy}"));
                values.SetAppended(0, Encoding.UTF8.GetBytes($"w{copy}"));
                values.SetAppended(1, Encoding.UTF8.GetBytes(copy == 2 ? "'two words'" : "one"));
                // The file's token stays readable whatever replaced it.
                Assert.Equal(row == 0 ? "1" : row == 2 ? "3" : "4", Encoding.UTF8.GetString(values.FileRaw(1)));
                sink.Emit(0);
            }
            values.Replace(0, "x"u8);
            values.Restore(0);
            values.RestoreAll();
            sink.Emit(1);
        }, CancellationToken.None);
        string[] outputs = streams.Select(s => Encoding.UTF8.GetString(s.ToArray())).ToArray();
        Assert.Equal(
            "000001@a.mrcs 1 w0 one\n000001@a.mrcs 11 w1 one\n000001@a.mrcs 22 w2 'two words'\n" +
            "000003@a.mrcs 3 w0 one\n000003@a.mrcs 11 w1 one\n000003@a.mrcs 22 w2 'two words'\n" +
            "000004@a.mrcs 4 w0 one\n000004@a.mrcs 11 w1 one\n000004@a.mrcs 22 w2 'two words'\n", outputs[0]);
        Assert.Equal("000001@a.mrcs 1 m1.mrc\n'000002@stack two.mrcs' 2 \"m 2.mrc\"\n000003@a.mrcs 3 m3.mrc\n000004@a.mrcs 4\n;text value\non two lines\n;\n", outputs[1]);

        // A row sent nowhere, to a destination that does not exist, or without its appended value fails.
        Assert.Throws<InvalidOperationException>(() =>
            star.FanOutRows(block, [Stream.Null], [[0]], (_, _, sink) => sink.Emit(1), CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() =>
            star.FanOutRows(block, [Stream.Null], [[-1]], (_, _, sink) => sink.Emit(0), CancellationToken.None));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            star.FanOutRows(block, [Stream.Null], [[-1 - StarRowBuffer.AppendedSlots]], (_, _, sink) => sink.Emit(0), CancellationToken.None));
    }

    [Fact]
    public void FannedOutRowsCostNoAllocations()
    {
        const int rows = 100_000;
        string path = Path.Combine(_root, "fan-out.star");
        using (var writer = new StreamWriter(path))
        {
            writer.Write("data_particles\n\nloop_\n_rlnImageName #1\n_rlnClassNumber #2\n_rlnAngleRot #3\n_bmPca3dValid #4\n");
            for (int r = 0; r < rows; r++)
                writer.Write(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r + 1:D6}@stacks/particles.mrcs {r % 5} {r * 0.25} 1\n"));
        }
        var star = new StreamingStar(path, CancellationToken.None);
        var block = star.FindBlock("particles");
        byte[] cls = "7"u8.ToArray(), angle = "123.456789012345"u8.ToArray();
        void FanOut(long row, StarRowBuffer values, StarRowSink sink)
        {
            if (row % 3 == 2)
            {
                sink.Emit(1);
                return;
            }
            // Up to four rows per source row, each re-posed and classed.
            for (int copy = 0; copy < 4; copy++)
            {
                values.RestoreAll();
                values.Replace(1, cls);
                values.Replace(2, angle);
                values.SetAppended(0, cls);
                sink.Emit(0);
            }
        }
        StreamingStar.StarRowFanOut fanOut = FanOut;
        var destinations = new[] { Stream.Null, Stream.Null };
        IReadOnlyList<int>[] columns = [[0, 1, 2, -1], [0, 1, 2]];
        star.FanOutRows(block, destinations, columns, fanOut, CancellationToken.None); // Warm-up.
        long before = GC.GetAllocatedBytesForCurrentThread();
        star.FanOutRows(block, destinations, columns, fanOut, CancellationToken.None);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 64L * rows, $"{allocated:N0} bytes for {rows:N0} rows");
        Assert.True(allocated < 1024 * 1024, $"{allocated:N0} bytes for {rows:N0} rows");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
