using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LogHarbor.Tests.Auth;

/// <summary>Certificates made while the test runs, so no key is ever committed.</summary>
internal static class TestCertificates
{
    private static readonly DateTimeOffset Yesterday = DateTimeOffset.UtcNow.AddDays(-1);

    public static X509Certificate2 Authority(string commonName = "Test Root CA") =>
        Authority(commonName, Yesterday, Yesterday.AddYears(1));

    public static X509Certificate2 Authority(string commonName, DateTimeOffset from, DateTimeOffset to) =>
        SelfSigned(commonName, isAuthority: true, from, to);

    public static X509Certificate2 NotAnAuthority() =>
        SelfSigned("dc01.corp.example", isAuthority: false, Yesterday, Yesterday.AddYears(1));

    /// <summary>What a directory on 127.0.0.1 would present, signed by the given CA. By address,
    /// because libldap checks "localhost" against the machine's own host name instead.</summary>
    public static X509Certificate2 ForLoopback(X509Certificate2 authority)
    {
        using var key = RSA.Create(2048);
        var request = Request("test directory", key, isAuthority: false);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var issued = request.Create(authority, Yesterday, Yesterday.AddMonths(1), serialNumber: [1]);
        return issued.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 SelfSigned(
        string commonName, bool isAuthority, DateTimeOffset from, DateTimeOffset to)
    {
        using var key = RSA.Create(2048);
        return Request(commonName, key, isAuthority).CreateSelfSigned(from, to);
    }

    private static CertificateRequest Request(string commonName, RSA key, bool isAuthority)
    {
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName(commonName);
        var request = new CertificateRequest(
            name.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isAuthority, false, 0, critical: true));
        return request;
    }
}
