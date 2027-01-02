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

/// <summary>Where a directory stops answering while it keeps the connection open.</summary>
internal enum Silence
{
    None,
    FromAccept,
    /// <summary>After the first bytes of its TLS answer.</summary>
    InsideTlsAnswer,
    AtStartTls,
    AfterStartTlsAnswer,
    AtBind,
    /// <summary>Once a password has arrived; the anonymous bind before it is answered.</summary>
    AtPassword,
    AtSearch,
    /// <summary>After the first bytes of its answer to a search.</summary>
    InsideSearchAnswer,
}

/// <summary>
/// Just enough of an LDAP server (RFC 4511) to sign in by UPN, which OpenLDAP does not offer: it
/// accepts every bind and answers searches from a fixed list, in the order given.
/// </summary>
internal sealed class FakeDirectory : IDisposable
{
    private const int ExtendedRequest = 23;

    private const int SearchRequest = 3;

    private const int ExtensibleMatch = 9;

    private const string PagingControl = "1.2.840.113556.1.4.319";

    /// <summary>A TLS 1.2 handshake record of 100 bytes, of which only the first is sent.</summary>
    private static readonly byte[] StartOfServerHello = [0x16, 0x03, 0x03, 0x00, 0x64, 0x02];

    private readonly TcpListener _listener;
    private readonly DirectoryEntry[] _entries;

    public FakeDirectory(params DirectoryEntry[] entries) : this(IPAddress.Loopback, entries)
    {
    }

    public FakeDirectory(IPAddress address, params DirectoryEntry[] entries) : this(address, 0, entries)
    {
    }

    /// <summary>The servers of one directory share a port, so here they differ by loopback address.</summary>
    public FakeDirectory(IPAddress address, int port, params DirectoryEntry[] entries)
    {
        _listener = new TcpListener(address, port);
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

    /// <summary>The result of a bind with a password, where it differs from <see cref="BindResult"/>.</summary>
    public byte? PasswordResult { get; init; }

    /// <summary>Closes the connection instead of answering a bind with a password.</summary>
    public bool HangsUpAtPassword { get; init; }

    /// <summary>How long every answer takes.</summary>
    public TimeSpan Delay { get; init; }

    /// <summary>The passwords received so far.</summary>
    public ConcurrentQueue<string> Passwords { get; } = new();

    /// <summary>The result of every search.</summary>
    public byte SearchResult { get; init; }

    /// <summary>What the nested-group rule finds. None by default, as in a directory without the rule.</summary>
    public IReadOnlyList<string> NestedGroups { get; init; } = [];

    /// <summary>The most entries one answer holds; Active Directory's default (MaxPageSize).</summary>
    public int PageLimit { get; init; } = 1000;

    /// <summary>Whether the paging control (RFC 2696) is known here.</summary>
    public bool Pages { get; init; } = true;

    /// <summary>How many nested-group answers go well before <see cref="NestedResult"/> sets in.</summary>
    public int HealthyPages { get; init; } = int.MaxValue;

    /// <summary>The result after the healthy answers; null is silence.</summary>
    public byte? NestedResult { get; init; }

    /// <summary>Sent in place of a well-formed paging answer.</summary>
    public byte[]? PagingAnswer { get; init; }

    /// <summary>How many nested-group searches were received.</summary>
    public int NestedSearches => _nestedSearches;

    private int _nestedSearches;

    /// <summary>The free text a directory may add to any result.</summary>
    public string Diagnostic { get; init; } = "";

    /// <summary>Shown along with <see cref="Certificate"/>.</summary>
    public X509Certificate2Collection Issuers { get; init; } = [];

    public Silence Silence { get; private set; }

    public FakeDirectory FallSilent(Silence silence)
    {
        Silence = silence;
        return this;
    }

    private readonly CancellationTokenSource _running = new();

    /// <summary>How many connections were opened so far.</summary>
    public int Connections => _connections;

    /// <summary>The LDAP operations received so far, by their tag (RFC 4511): 0 is a bind, 23 StartTLS.</summary>
    public ConcurrentQueue<int> Operations { get; } = new();

    /// <summary>How many connections the client closed while the directory was silent.</summary>
    public int ClosedByClient => _closedByClient;

    private int _connections;

    private int _closedByClient;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Dispose()
    {
        _listener.Stop();
        _running.Cancel();
    }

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
        var running = _running.Token;
        Stream stream = connection.GetStream();
        if (Silence == Silence.FromAccept)
        {
            await StaySilentAsync(stream, running);
        }
        if (Silence == Silence.InsideTlsAnswer && !StartTls)
        {
            await StopInsideTlsAnswerAsync(stream, running);
        }
        if (Certificate is not null && !StartTls)
        {
            stream = await SecureAsync(stream, Certificate, Issuers);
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
                var password = PasswordIn(buffer.AsMemory(0, length));
                var replies = Answer(buffer.AsMemory(0, length));
                if (password is not null)
                {
                    Passwords.Enqueue(password);
                    if (HangsUpAtPassword)
                    {
                        return;
                    }
                    if (Silence == Silence.AtPassword)
                    {
                        await StaySilentAsync(stream, running);
                    }
                }
                await Task.Delay(Delay, running);
                if ((Silence, Operations.Last()) is (Silence.AtBind, 0) or (Silence.AtStartTls, ExtendedRequest)
                    or (Silence.AtSearch, SearchRequest))
                {
                    await StaySilentAsync(stream, running);
                }
                if (Silence == Silence.InsideSearchAnswer && Operations.Last() == SearchRequest)
                {
                    await stream.WriteAsync(replies[0].AsMemory(0, 3), running);
                    await StaySilentAsync(stream, running);
                }
                foreach (var reply in replies)
                {
                    await stream.WriteAsync(reply);
                }
                if (Silence == Silence.AfterStartTlsAnswer && Operations.Last() == ExtendedRequest)
                {
                    await StaySilentAsync(stream, running);
                }
                if (Silence == Silence.InsideTlsAnswer && Operations.Last() == ExtendedRequest)
                {
                    await StopInsideTlsAnswerAsync(stream, running);
                }
                buffer.AsSpan(length, filled - length).CopyTo(buffer);
                filled -= length;
                if (StartTls && Certificate is not null && Operations.Last() == ExtendedRequest)
                {
                    stream = await SecureAsync(stream, Certificate, Issuers);
                }
            }
        }
    }

    private async Task StaySilentAsync(Stream stream, CancellationToken running)
    {
        var ignored = new byte[1024];
        while (await stream.ReadAsync(ignored, running) > 0)
        {
        }
        Interlocked.Increment(ref _closedByClient);
    }

    private async Task StopInsideTlsAnswerAsync(Stream stream, CancellationToken running)
    {
        await stream.ReadExactlyAsync(new byte[1], running); // the client speaks first
        // libldap blocks on these bytes only if it was already waiting for them; on a busy machine they
        // could be there before it looked, and then its own 5 s limit ended the attempt
        await Task.Delay(TimeSpan.FromSeconds(1), running);
        await stream.WriteAsync(StartOfServerHello, running);
        await StaySilentAsync(stream, running);
    }

    private static async Task<Stream> SecureAsync(
        Stream stream, X509Certificate2 certificate, X509Certificate2Collection issuers)
    {
        var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(certificate, issuers, offline: true),
        });
        return tls;
    }

    private static Asn1Tag Application(int number) => new(TagClass.Application, number, isConstructed: true);

    /// <summary>Null for anything but a simple bind with a password.</summary>
    private static string? PasswordIn(ReadOnlyMemory<byte> message)
    {
        var envelope = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
        envelope.ReadInteger();
        if (!envelope.PeekTag().HasSameClassAndValue(Application(0)))
        {
            return null;
        }
        var bind = envelope.ReadSequence(Application(0));
        bind.ReadInteger(); // version
        bind.ReadOctetString(); // name
        var password = Encoding.UTF8.GetString(bind.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
        return password.Length == 0 ? null : password;
    }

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
            return [Result(id, 1, PasswordIn(message) is null ? BindResult : PasswordResult ?? BindResult)];
        }
        if (operation.TagValue != SearchRequest)
        {
            return []; // unbind
        }

        var search = envelope.ReadSequence(Application(SearchRequest));
        var baseDn = Text(search);
        var wholeTree = search.ReadEncodedValue().Span[^1] != 0; // scope: 0 is the base entry alone
        search.ReadEncodedValue(); // aliases
        search.ReadEncodedValue(); // size limit
        search.ReadEncodedValue(); // time limit
        search.ReadEncodedValue(); // types only
        var filter = search.ReadEncodedValue();
        if (new AsnReader(filter, AsnEncodingRules.BER).PeekTag().TagValue == ExtensibleMatch)
        {
            return AnswerNested(id, envelope);
        }

        var found = _entries.Where(entry =>
            (wholeTree ? entry.Dn.EndsWith(baseDn, StringComparison.OrdinalIgnoreCase)
                : entry.Dn.Equals(baseDn, StringComparison.OrdinalIgnoreCase))
            && Matches(new AsnReader(filter, AsnEncodingRules.BER), entry));
        return [.. found.Select(entry => Entry(id, entry)), Result(id, 5, SearchResult)];
    }

    /// <summary>As Active Directory does: without paging the answer stops at the limit with an error,
    /// with it the client asks for the rest with the cookie, here the number of entries sent.</summary>
    private List<byte[]> AnswerNested(int id, AsnReader envelope)
    {
        const byte sizeLimitExceeded = 4, unavailableCriticalExtension = 12;
        var healthy = Interlocked.Increment(ref _nestedSearches) <= HealthyPages;
        if (!healthy && NestedResult is null)
        {
            return [];
        }
        var (paged, critical, size, sent) = ReadPaging(envelope);
        if (paged && critical && !Pages)
        {
            return [Result(id, 5, unavailableCriticalExtension)];
        }
        paged &= Pages;
        var page = NestedGroups.Skip(sent).Take(paged ? Math.Min(size, PageLimit) : PageLimit).ToList();
        var entries = page.Select(dn => Entry(id, new DirectoryEntry(dn)));
        var more = sent + page.Count < NestedGroups.Count;
        if (!healthy)
        {
            return [.. entries, Result(id, 5, NestedResult!.Value)];
        }
        return paged
            ? [.. entries, Result(id, 5, 0, PagingAnswer ?? PagingValue(more ? $"{sent + page.Count}" : ""))]
            : [.. entries, Result(id, 5, more ? sizeLimitExceeded : (byte)0)];
    }

    private static (bool Paged, bool Critical, int Size, int Sent) ReadPaging(AsnReader envelope)
    {
        if (!envelope.HasData)
        {
            return default;
        }
        var control = envelope.ReadSequence(Controls).ReadSequence();
        if (Text(control) != PagingControl)
        {
            return default;
        }
        var critical = control.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean) && control.ReadBoolean();
        var value = new AsnReader(control.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
        value.TryReadInt32(out var size);
        var cookie = Text(value);
        return (true, critical, size, cookie.Length == 0 ? 0 : int.Parse(cookie));
    }

    private static byte[] PagingValue(string cookie)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(0); // the total, which Active Directory does not tell either
            writer.WriteOctetString(Encoding.UTF8.GetBytes(cookie));
        }
        return writer.Encode();
    }

    private static readonly Asn1Tag Controls = new(TagClass.ContextSpecific, 0, isConstructed: true);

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

    private static byte[] Message(int id, int operation, Action<AsnWriter> body, byte[]? paging = null)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(Application(operation)))
            {
                body(writer);
            }
            if (paging is not null)
            {
                using (writer.PushSequence(Controls))
                using (writer.PushSequence())
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(PagingControl));
                    writer.WriteOctetString(paging);
                }
            }
        }
        return writer.Encode();
    }

    private byte[] Result(int id, int operation, byte code, byte[]? paging = null) => Message(id, operation, writer =>
    {
        writer.WriteEncodedValue([0x0a, 0x01, code]);
        writer.WriteOctetString([]);
        writer.WriteOctetString(Encoding.UTF8.GetBytes(Diagnostic));
    }, paging);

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
