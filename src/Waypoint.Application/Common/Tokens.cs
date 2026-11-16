using System.Security.Cryptography;
using System.Text;

namespace Waypoint.Application.Common;

/// <summary>
/// High-entropy bearer secrets (invitation links, API keys). Because they are random, a fast unsalted
/// SHA-256 is the right hash — unlike passwords, there is nothing to brute-force.
/// </summary>
public static class Tokens
{
    public static string NewToken(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
