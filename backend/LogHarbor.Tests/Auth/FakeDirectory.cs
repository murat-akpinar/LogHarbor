using System.Collections.Concurrent;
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
    private const int ExtendedRequest = 23;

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

    /// <summary>The certificate is shown after StartTLS instead of from the first byte. Without one,
    /// StartTLS is refused, as a directory that has no certificate does.</summary>
    public bool StartTls { get; init; }

    /// <summary>The result of every bind, anonymous ones included.</summary>
    public byte BindResult { get; init; }

    /// <summary>How many connections were opened so far.</summary>
    public int Connections => _connections;

    /// <summary>The LDAP operations received so far, by their tag (RFC 4511): 0 is a bind, 23 StartTLS.</summary>
    public ConcurrentQueue<int> Operations { get; } = new();

    private int _connections;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Dispose() => _listener.Stop();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref _connections);
                _ = ServeAsync(client);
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
        Stream stream = connection.GetStream();
        if (Certificate is not null && !StartTls)
        {
            stream = await SecureAsync(stream, Certificate);
        }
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
                if (StartTls && Certificate is not null && Operations.Last() == ExtendedRequest)
                {
                    stream = await SecureAsync(stream, Certificate);
                }
            }
        }
    }

    private static async Task<Stream> SecureAsync(Stream stream, X509Certificate2 certificate)
    {
        var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(certificate);
        return tls;
    }

    private static Asn1Tag Application(int number) => new(TagClass.Application, number, isConstructed: true);

    private List<byte[]> Answer(ReadOnlyMemory<byte> message)
    {
        var envelope = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
        envelope.TryReadInt32(out var id);
        var operation = envelope.PeekTag();
        Operations.Enqueue(operation.TagValue);
        if (operation.TagValue == ExtendedRequest)
        {
            const byte success = 0, protocolError = 2;
            return [Result(id, 24, StartTls && Certificate is not null ? success : protocolError)];
        }
        if (operation.TagValue == 0)
        {
            return [Result(id, 1, BindResult)];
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

    private static byte[] Result(int id, int operation, byte code = 0) => Message(id, operation, writer =>
    {
        writer.WriteEncodedValue([0x0a, 0x01, code]);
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
