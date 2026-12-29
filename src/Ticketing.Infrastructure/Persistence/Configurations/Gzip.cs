using System.IO.Compression;
using System.Text;

namespace Ticketing.Infrastructure.Persistence.Configurations;

/// <summary>Stores text as gzipped UTF-8, which SQL Server's <c>DECOMPRESS</c> can also read.</summary>
internal static class Gzip
{
    /// <summary>Compresses text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The compressed bytes.</returns>
    public static byte[] Compress(string text)
    {
        using var output = new MemoryStream();

        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
    }

    /// <summary>Restores text compressed by <see cref="Compress"/>.</summary>
    /// <param name="bytes">The compressed bytes.</param>
    /// <returns>The text.</returns>
    public static string Decompress(byte[] bytes)
    {
        using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
