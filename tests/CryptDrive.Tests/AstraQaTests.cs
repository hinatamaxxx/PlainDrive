using System.IO;
using System.Net;
using CryptDrive.Google;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// A file's bytes that stop arriving half way (GPT-6.2-astra's QA, collab-audit-astra-low-part2.md §3). At the time of
/// the audit the read failed with what had arrived; since 1.0 the rest of the range is asked for again from where it
/// stopped (<see cref="DriveApi.ReadAsync"/>), each byte is counted once, and a connection that keeps dropping still
/// fails the read after a few tries.
/// </summary>
public class AstraQaTests
{
    /// <summary>A body handed out one byte per read; after <paramref name="dropAfter"/> bytes the connection drops.</summary>
    private sealed class Body(byte[] bytes, int? dropAfter) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (dropAfter is { } after && Position == after) throw new IOException("fixture disconnect");
            return base.ReadAsync(buffer[..1], token);
        }
    }

    /// <summary>A file of seven bytes (…, 10, 20 at 5 and 6); <paramref name="dropAfter"/> says after how many bytes the answer to each request (by its number) drops.</summary>
    private sealed class Handler(Func<int, int?> dropAfter) : HttpMessageHandler
    {
        private static readonly byte[] File = [1, 2, 3, 4, 5, 10, 20];
        public readonly List<string> Ranges = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var range = request.Headers.Range!.Ranges.Single();
            Ranges.Add(request.Headers.Range.ToString());
            var (from, to) = ((int)range.From!.Value, (int)Math.Min(range.To!.Value, File.Length - 1));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new Body(File[from..(to + 1)], dropAfter(Ranges.Count)))
            });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RangeBodyRead(bool drop)
    {
        // (the first answer drops after one byte; the next ones arrive whole)
        using var handler = new Handler(request => drop && request == 1 ? 1 : null);
        var api = new DriveApi(_ => Task.FromResult("fixture"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var bytes = new byte[2];
        var received = 0;
        Assert.Equal(2, await api.ReadAsync("fixture", 5, bytes, CancellationToken.None, n => received += n));
        Assert.Equal(2, received);
        Assert.Equal(new byte[] { 10, 20 }, bytes);
        // The rest only is asked for again, from where it stopped.
        Assert.Equal(drop ? ["bytes=5-6", "bytes=6-6"] : new[] { "bytes=5-6" }, handler.Ranges);
    }

    [Fact]
    public async Task A_body_that_keeps_dropping_fails_the_read_after_a_few_tries()
    {
        using var handler = new Handler(_ => 0);
        var api = new DriveApi(_ => Task.FromResult("fixture"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        var received = 0;
        await Assert.ThrowsAsync<IOException>(() => api.ReadAsync("fixture", 5, new byte[2], CancellationToken.None, n => received += n));
        Assert.Equal(0, received);
        Assert.Equal(5, handler.Ranges.Count);
        Assert.All(handler.Ranges, range => Assert.Equal("bytes=5-6", range));
    }

    /// <summary>
    /// A read that reaches the end the reader knows asks for one byte more: a file that grew since is "changed", never
    /// read as the whole file up to its old end (F52-07).
    /// </summary>
    [Fact]
    public async Task A_read_to_the_end_the_reader_knows_tells_a_file_that_grew()
    {
        using var handler = new Handler(_ => null);
        var api = new DriveApi(_ => Task.FromResult("fixture"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };
        // The reader knows the file as 5 bytes long; it holds 7.
        var error = await Assert.ThrowsAsync<DriveItemChangedException>(() => api.ReadAsync("fixture", 0, new byte[5], CancellationToken.None, null, expectedSize: 5));
        Assert.True(error.ActualSize > 5);
        Assert.Equal(["bytes=0-5"], handler.Ranges);
        // As long as the reader is right about the end, the same read is an ordinary one.
        var whole = new byte[7];
        Assert.Equal(7, await api.ReadAsync("fixture", 0, whole, CancellationToken.None, null, expectedSize: 7));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 10, 20 }, whole);
    }
}
