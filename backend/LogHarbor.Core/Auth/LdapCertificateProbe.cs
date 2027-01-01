using System.Formats.Asn1;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LogHarbor.Core.Events;

namespace LogHarbor.Core.Auth;

/// <summary>
/// Finds out why libldap refused the directory's certificate, which libldap itself never says.
/// </summary>
/// <remarks>
/// Only explains a failure that has already happened: it sends no credentials, refuses every
/// certificate, and its answer is text. It opens a second connection, so it runs for the admin's
/// Test button and never for a login, which anyone can send.
/// </remarks>
public static class LdapCertificateProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private const int MaxNamesLength = 200;

    private const int MaxReplyBytes = 4096;

    /// <summary>LDAPMessage 1, ExtendedRequest 1.3.6.1.4.1.1466.20037 (RFC 4511, 4.14.1).</summary>
    private static readonly byte[] StartTlsRequest =
        [0x30, 0x1d, 0x02, 0x01, 0x01, 0x77, 0x18, 0x80, 0x16, .. "1.3.6.1.4.1.1466.20037"u8];

    /// <summary>A sentence for the admin. Says so when the reason cannot be found.</summary>
    public static async Task<string> ExplainAsync(LdapSettings settings, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        string? verdict = null;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(settings.Host, settings.Port, deadline.Token);
            var network = client.GetStream();
            if (settings.Security == LdapSecurity.StartTls)
            {
                await StartTlsAsync(network, deadline.Token);
            }
            await using var tls = new SslStream(network);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = settings.Host,
                CertificateChainPolicy = ChainPolicy(settings.CaCertificatePem),
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                {
                    if (certificate is X509Certificate2 shown && chain is not null)
                    {
                        verdict = Judge(shown, chain, errors, settings);
                    }
                    return false;
                },
            }, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unknown(settings, "a second connection to look at the certificate timed out");
        }
        catch (Exception exception) when (exception is SocketException or InvalidDataException or AsnContentException)
        {
            return Unknown(settings, "a second connection to look at the certificate failed");
        }
        catch (CryptographicException)
        {
            return "The directory's certificate could not be read.";
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException)
        {
            // expected: the callback refuses every certificate, and verdict says what it saw
        }
        return verdict ?? "The directory ended the handshake without showing a certificate: most likely it has none, "
            + "or this port does not speak TLS.";
    }

    /// <remarks>
    /// libldap takes a host for an address only while it sees digits and dots before the first colon, so
    /// it sends fd00::1 as the TLS server name. A directory on GnuTLS hangs up over that, one on OpenSSL
    /// does not (measured with libldap 2.6.10, 2027-01-01).
    /// </remarks>
    private static string Unknown(LdapSettings settings, string why)
    {
        var sentAsName = settings.Host.Contains(':')
            && settings.Host.TakeWhile(c => c != ':').Any(char.IsAsciiLetter);
        return $"The reason is not known: {why}." + (sentAsName
            ? " Some directories refuse a TLS connection to an IPv6 address with a letter before its first colon: "
              + "use the directory's DNS name."
            : "");
    }

    private static X509ChainPolicy ChainPolicy(string? pem)
    {
        // no system list: the image's libldap does not read it either
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            // a certificate may name a URL to fetch its issuer from, and this one is not trusted
            DisableCertificateDownloads = true,
        };
        if (pem is not null)
        {
            policy.CustomTrustStore.ImportFromPem(pem);
        }
        return policy;
    }

    private static string Judge(
        X509Certificate2 shown, X509Chain chain, SslPolicyErrors errors, LdapSettings settings)
    {
        var reasons = new List<string>();
        if (!LeadsToTrusted(chain))
        {
            reasons.Add($"it was issued by \"{DisplayName.Clean(shown.Issuer)}\" and " + (settings.CaCertificatePem is null
                ? "no CA certificate is uploaded to check it against"
                : "does not lead to the CA certificate it was checked against"));
        }
        var now = DateTime.UtcNow;
        foreach (var certificate in chain.ChainElements.Select(element => element.Certificate))
        {
            if (certificate.NotAfter.ToUniversalTime() < now)
            {
                reasons.Add($"\"{DisplayName.Clean(certificate.Subject)}\" expired on " +
                    $"{certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}");
            }
            else if (certificate.NotBefore.ToUniversalTime() > now)
            {
                reasons.Add($"\"{DisplayName.Clean(certificate.Subject)}\" is not valid before " +
                    $"{certificate.NotBefore.ToUniversalTime():yyyy-MM-dd}, or this server's clock is wrong");
            }
        }
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            reasons.Add($"it is for {NamesOf(shown)}, not for {DisplayName.Clean(settings.Host)}");
        }
        return reasons.Count > 0
            // the directory decides how many certificates it shows, and so how many reasons there are
            ? DisplayName.Clean($"The directory's certificate was refused: {string.Join("; ", reasons)}.",
                LdapAuthResult.MaxTextLength)
            : Unknown(settings, "LogHarbor's own check of the directory's certificate found nothing wrong with it");
    }

    /// <summary>libldap trusts every uploaded certificate by itself, .NET only a self-signed one, so an
    /// uploaded intermediate counts here although the chain is called incomplete.</summary>
    private static bool LeadsToTrusted(X509Chain chain)
    {
        var status = chain.ChainStatus.Aggregate(
            X509ChainStatusFlags.NoError, (all, one) => all | one.Status);
        if (status.HasFlag(X509ChainStatusFlags.NotSignatureValid))
        {
            return false;
        }
        return (status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) == 0
            || chain.ChainElements.Any(element => chain.ChainPolicy.CustomTrustStore.Contains(element.Certificate));
    }

    private static string NamesOf(X509Certificate2 certificate)
    {
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
            .SelectMany(extension => extension.EnumerateDnsNames()
                .Concat(extension.EnumerateIPAddresses().Select(address => address.ToString())))
            .ToList();
        return DisplayName.Clean(names.Count > 0 ? string.Join(", ", names) : certificate.Subject, MaxNamesLength);
    }

    private static async Task StartTlsAsync(NetworkStream network, CancellationToken cancellationToken)
    {
        await network.WriteAsync(StartTlsRequest, cancellationToken);
        var reply = new byte[MaxReplyBytes];
        var filled = 0;
        // the server stays silent after its reply until the handshake starts, so nothing else is read
        while (!AsnDecoder.TryReadEncodedValue(reply.AsSpan(0, filled), AsnEncodingRules.BER, out _, out _, out _, out _))
        {
            var read = await network.ReadAsync(reply.AsMemory(filled), cancellationToken);
            if (read == 0)
            {
                throw new InvalidDataException("no complete answer to StartTLS");
            }
            filled += read;
        }
        var message = new AsnReader(reply.AsMemory(0, filled), AsnEncodingRules.BER).ReadSequence();
        message.ReadInteger();
        var response = message.ReadSequence(new Asn1Tag(TagClass.Application, 24, isConstructed: true));
        if (response.ReadEnumeratedBytes().Span is not [0])
        {
            throw new InvalidDataException("StartTLS was refused");
        }
    }
}
