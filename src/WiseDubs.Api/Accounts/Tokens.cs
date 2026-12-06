using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;

namespace WiseDubs.Api.Accounts;

public static class Tokens
{
    public const string Scheme = "WiseDubsBearer";

    public static bool TryRead(HttpRequest request, out byte[] token)
    {
        token = [];
        var header = request.Headers.Authorization.ToString();
        const string prefix = "bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            token = Base64Url.DecodeFromChars(header[prefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        return token.Length == 32;
    }

    public static byte[] Hash(byte[] token) => SHA256.HashData(token);

    public static string Ip(IPAddress? address) =>
        address is null ? "unknown" :
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
}
