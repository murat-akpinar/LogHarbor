using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LogHarbor.Tests.Auth;

/// <summary>One directory entry; attribute names are compared without case, as LDAP does.</summary>
internal sealed record DirectoryEntry(string Dn, params (string Name, string Value)[] Attributes);

/// <summary>
/// Just enough of an LDAP server (RFC 4511) to sign in by UPN, which OpenLDAP does not offer: it
/// accepts every bind and answers searches from a fixed list, in the order given.
/// </summary>
internal sealed class FakeDirectory : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly DirectoryEntry[] _entries;

    public FakeDirectory(params DirectoryEntry[] entries)
    {
        _entries = entries;
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>When set, the directory speaks LDAPS and shows this certificate.</summary>
    public X509Certificate2? Certificate { get; init; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Dispose() => _listener.Stop();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync());
            }
        }
        catch (Exception stopped) when (stopped is SocketException or ObjectDisposedException)
        {
            // Dispose stopped the listener
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var connection = client;
        await using var stream = await OpenStreamAsync(connection);
        var buffer = new byte[64 * 1024];
        var filled = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(filled))) > 0)
        {
            filled += read;
            while (AsnDecoder.TryReadEncodedValue(
                buffer.AsSpan(0, filled), AsnEncodingRules.BER, out _, out _, out _, out var length))
            {
                foreach (var reply in Answer(buffer.AsMemory(0, length)))
                {
                    await stream.WriteAsync(reply);
                }
                buffer.AsSpan(length, filled - length).CopyTo(buffer);
                filled -= length;
            }
        }
    }

    private async Task<Stream> OpenStreamAsync(TcpClient connection)
    {
        if (Certificate is null)
        {
            return connection.GetStream();
        }
        var tls = new SslStream(connection.GetStream());
        await tls.AuthenticateAsServerAsync(Certificate);
        return tls;
    }

    private static Asn1Tag Application(int number) => new(TagClass.Application, number, isConstructed: true);

    private List<byte[]> Answer(ReadOnlyMemory<byte> message)
    {
        var envelope = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
        envelope.TryReadInt32(out var id);
        var operation = envelope.PeekTag();
        if (operation.TagValue == 0)
        {
            return [Result(id, 1)];
        }
        if (operation.TagValue != 3)
        {
            return []; // unbind
        }

        var search = envelope.ReadSequence(Application(3));
        var baseDn = Text(search);
        var wholeTree = search.ReadEncodedValue().Span[^1] != 0; // scope: 0 is the base entry alone
        search.ReadEncodedValue(); // aliases
        search.ReadEncodedValue(); // size limit
        search.ReadEncodedValue(); // time limit
        search.ReadEncodedValue(); // types only
        var filter = search.ReadEncodedValue();

        var found = _entries.Where(entry =>
            (wholeTree ? entry.Dn.EndsWith(baseDn, StringComparison.OrdinalIgnoreCase)
                : entry.Dn.Equals(baseDn, StringComparison.OrdinalIgnoreCase))
            && Matches(new AsnReader(filter, AsnEncodingRules.BER), entry));
        return [.. found.Select(entry => Entry(id, entry)), Result(id, 5)];
    }

    private static bool Matches(AsnReader filter, DirectoryEntry entry)
    {
        var tag = filter.PeekTag();
        switch (tag.TagValue)
        {
            case 1: // or
                var any = filter.ReadSetOf(skipSortOrderValidation: true, tag);
                while (any.HasData)
                {
                    if (Matches(new AsnReader(any.ReadEncodedValue(), AsnEncodingRules.BER), entry))
                    {
                        return true;
                    }
                }
                return false;
            case 3: // equality
                var equality = filter.ReadSequence(tag);
                var (name, value) = (Text(equality), Text(equality));
                return entry.Attributes.Any(attribute =>
                    attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                    && attribute.Value.Equals(value, StringComparison.OrdinalIgnoreCase));
            case 7: // present, only ever asked of objectClass
                return true;
            default:
                throw new NotSupportedException($"filter {tag.TagValue} is not one the authenticator sends");
        }
    }

    private static string Text(AsnReader reader) => Encoding.UTF8.GetString(reader.ReadOctetString());

    private static byte[] Message(int id, int operation, Action<AsnWriter> body)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(Application(operation)))
            {
                body(writer);
            }
        }
        return writer.Encode();
    }

    private static byte[] Result(int id, int operation) => Message(id, operation, writer =>
    {
        writer.WriteEncodedValue([0x0a, 0x01, 0x00]); // success
        writer.WriteOctetString([]);
        writer.WriteOctetString([]);
    });

    private static byte[] Entry(int id, DirectoryEntry entry) => Message(id, 4, writer =>
    {
        writer.WriteOctetString(Encoding.UTF8.GetBytes(entry.Dn));
        using (writer.PushSequence())
        {
            foreach (var attribute in entry.Attributes.GroupBy(attribute => attribute.Name))
            {
                using (writer.PushSequence())
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute.Key));
                    using (writer.PushSetOf())
                    {
                        foreach (var (_, value) in attribute)
                        {
                            writer.WriteOctetString(Encoding.UTF8.GetBytes(value));
                        }
                    }
                }
            }
        }
    });
}
