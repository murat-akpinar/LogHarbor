using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LogHarbor.Core.Events;

namespace LogHarbor.Core.Auth;

/// <summary>What an admin needs to recognise a CA certificate. Times are UTC; the fingerprint is
/// SHA-256 over the DER form, as `openssl x509 -fingerprint -sha256` prints it, without colons.</summary>
public sealed record LdapCertificateInfo(
    string Subject, string Issuer, DateTime NotBefore, DateTime NotAfter, string Sha256);

/// <summary>The message says what is wrong with the file and is written for the admin who sent it.</summary>
public sealed class LdapCertificateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads the CA certificate(s) the directory's own certificate is checked against.
/// </summary>
/// <remarks>
/// A root and its intermediates usually travel in one file, so a short chain is accepted, but every
/// member becomes a trust anchor: each has to pass on its own, and a whole system bundle does not fit.
/// </remarks>
public static class LdapCertificates
{
    public const int MaxBytes = 64 * 1024;

    private const int MaxCertificates = 5;

    private const int MaxNameLength = 256;

    private const string CertificateLabel = "CERTIFICATE";

    private const string NotACertificate =
        "This is not a certificate, or part of it is damaged. Send the CA certificate as PEM or DER.";

    private const string HasPrivateKey =
        "This file holds a private key. Send only the CA certificate, and treat that key as exposed " +
        "if the file was not meant to leave its server.";

    /// <summary>Checks an uploaded PEM or DER file and returns what to store: PEM written from the
    /// parsed certificates, so nothing else that was in the file is kept.</summary>
    /// <exception cref="LdapCertificateException">The file is not acceptable.</exception>
    public static string Import(byte[] content)
    {
        var certificates = Parse(content);
        try
        {
            foreach (var certificate in certificates)
            {
                RequireUsableAuthority(certificate);
            }
            return string.Join('\n', certificates.Select(certificate => certificate.ExportCertificatePem()));
        }
        catch (CryptographicException exception)
        {
            // extensions are decoded only when they are asked for
            throw new LdapCertificateException(NotACertificate, exception);
        }
        finally
        {
            certificates.ForEach(certificate => certificate.Dispose());
        }
    }

    /// <summary>Describes stored certificates. Does not repeat the date check: one that has expired
    /// since it was uploaded still has to be visible.</summary>
    /// <exception cref="LdapCertificateException">The stored text is damaged.</exception>
    public static IReadOnlyList<LdapCertificateInfo> Describe(string pem)
    {
        var certificates = Parse(Encoding.UTF8.GetBytes(pem));
        try
        {
            return certificates.Select(certificate => new LdapCertificateInfo(
                DisplayName.Clean(certificate.Subject, MaxNameLength),
                DisplayName.Clean(certificate.Issuer, MaxNameLength),
                certificate.NotBefore.ToUniversalTime(),
                certificate.NotAfter.ToUniversalTime(),
                certificate.GetCertHashString(HashAlgorithmName.SHA256))).ToList();
        }
        finally
        {
            certificates.ForEach(certificate => certificate.Dispose());
        }
    }

    /// <summary>For a caller that stopped reading at <see cref="MaxBytes"/>.</summary>
    public static LdapCertificateException TooLarge() =>
        new($"The file is larger than {MaxBytes / 1024} KB. Send only the directory's CA certificate.");

    private static void RequireUsableAuthority(X509Certificate2 certificate)
    {
        var name = DisplayName.Clean(certificate.Subject);
        if (certificate.Extensions.OfType<X509BasicConstraintsExtension>()
            .FirstOrDefault() is not { CertificateAuthority: true })
        {
            throw new LdapCertificateException(
                $"{name} is not a CA certificate. Send the certificate of the authority that issued the " +
                "directory's certificate, not the directory's own.");
        }
        var now = DateTime.UtcNow;
        if (certificate.NotAfter.ToUniversalTime() < now)
        {
            throw new LdapCertificateException(
                $"{name} expired on {certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}.");
        }
        if (certificate.NotBefore.ToUniversalTime() > now)
        {
            throw new LdapCertificateException(
                $"{name} is not valid yet: it starts on {certificate.NotBefore.ToUniversalTime():yyyy-MM-dd}. " +
                "Check the clock of this server if that looks wrong.");
        }
    }

    private static List<X509Certificate2> Parse(byte[] content)
    {
        if (content.Length == 0)
        {
            throw new LdapCertificateException("The file is empty.");
        }
        if (content.Length > MaxBytes)
        {
            throw TooLarge();
        }
        var certificates = new List<X509Certificate2>();
        try
        {
            foreach (var der in Encoded(content))
            {
                var certificate = X509CertificateLoader.LoadCertificate(der);
                certificates.Add(certificate);
                // the loader ignores bytes after the certificate; a key could be among them
                if (certificate.RawData.Length != der.Length)
                {
                    throw new LdapCertificateException(NotACertificate);
                }
            }
            return certificates;
        }
        catch (Exception exception) when (exception is CryptographicException or LdapCertificateException)
        {
            certificates.ForEach(certificate => certificate.Dispose());
            throw exception as LdapCertificateException ?? new LdapCertificateException(NotACertificate, exception);
        }
    }

    /// <summary>The DER form of each certificate in the file.</summary>
    private static List<byte[]> Encoded(byte[] content)
    {
        const string begin = "-----BEGIN ";
        var text = Encoding.UTF8.GetString(content);
        if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
        {
            throw new LdapCertificateException(HasPrivateKey);
        }
        if (!text.Contains(begin, StringComparison.Ordinal))
        {
            return X509Certificate2.GetCertContentType(content) == X509ContentType.Pkcs12
                ? throw new LdapCertificateException(HasPrivateKey)
                : [content];
        }

        var found = new List<byte[]>();
        ReadOnlySpan<char> rest = text;
        while (PemEncoding.TryFind(rest, out var block))
        {
            if (!rest[block.Label].SequenceEqual(CertificateLabel))
            {
                throw new LdapCertificateException(NotACertificate);
            }
            found.Add(Convert.FromBase64String(rest[block.Base64Data].ToString()));
            rest = rest[block.Location.End..];
        }
        // TryFind skips a block it cannot read; dropping it silently would store half a chain
        if (found.Count != text.Split(begin).Length - 1)
        {
            throw new LdapCertificateException(NotACertificate);
        }
        return found.Count <= MaxCertificates
            ? found
            : throw new LdapCertificateException(
                $"The file holds {found.Count} certificates; at most {MaxCertificates} are accepted. " +
                "Every one of them would be trusted, so send only the directory's own chain.");
    }
}
