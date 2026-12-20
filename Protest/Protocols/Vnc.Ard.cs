using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Protest.Protocols;

//Apple Remote Desktop authentication (security type 30): how macOS Screen Sharing takes a Mac account's username and password.
//The server sends a Diffie-Hellman generator, prime and public key. The client answers with the username and password, each in 64
//bytes ended by a NUL and filled up with random bytes, encrypted with AES-128-ECB under the MD5 of the shared secret, then its own
//public key. Numbers are big-endian, the size of the prime.
internal static partial class Vnc {
    private const byte SECURITY_ARD = 30;
    private const int ARD_FIELD = 64; //each of the username and the password, with its NUL
    private const int ARD_MAX_KEY_LENGTH = 1024;

    //The security type the gateway logs in with, of those the server offers, or 0 for none it can. A login with a username is a Mac
    //account's, so it goes to Apple's authentication where the server offers it. Otherwise the VNC password, or none at all.
    internal static byte ChooseSecurityType(byte[] offered, bool hasUsername) =>
        hasUsername && offered.Contains(SECURITY_ARD) ? SECURITY_ARD
        : offered.Contains(SECURITY_VNC_AUTH) ? SECURITY_VNC_AUTH
        : offered.Contains(SECURITY_NONE) ? SECURITY_NONE
        : (byte)0;

    //Reads the server's key, and answers with the login. Returns why it could not, or null.
    private static async Task<string> AuthenticateArd(NetworkStream stream, string username, string password, CancellationToken token) {
        byte[] header = await ReadExactly(stream, 4, token);
        ushort generator = (ushort)(header[0] << 8 | header[1]);
        int keyLength = header[2] << 8 | header[3];
        if (keyLength is 0 or > ARD_MAX_KEY_LENGTH) return "The server sent an invalid key";

        byte[] prime = await ReadExactly(stream, keyLength, token);
        byte[] serverPublicKey = await ReadExactly(stream, keyLength, token);

        byte[] response = ArdResponse(generator, prime, serverPublicKey, username, password);
        if (response is null) return "The server sent an invalid key";

        await stream.WriteAsync(response, token);
        return null;
    }

    //The encrypted login, then the client's public key. Null for a prime or a key that can not be.
    internal static byte[] ArdResponse(ushort generator, byte[] prime, byte[] serverPublicKey, string username, string password) {
        int length = prime.Length;
        BigInteger p = new BigInteger(prime, isUnsigned: true, isBigEndian: true);
        BigInteger serverKey = new BigInteger(serverPublicKey, isUnsigned: true, isBigEndian: true);
        if (p < 3 || generator < 2 || serverKey < 2 || serverKey >= p) return null;

        byte[] secret = RandomNumberGenerator.GetBytes(length);
        BigInteger privateKey = new BigInteger(secret, isUnsigned: true, isBigEndian: true) % (p - 2) + 1;
        byte[] publicKey = BigEndian(BigInteger.ModPow(generator, privateKey, p), length);
        byte[] shared = BigEndian(BigInteger.ModPow(serverKey, privateKey, p), length);

        byte[] login = RandomNumberGenerator.GetBytes(2 * ARD_FIELD);
        WriteField(login, 0, username);
        WriteField(login, ARD_FIELD, password);

        byte[] encrypted;
        using (Aes aes = Aes.Create()) {
            aes.Key = MD5.HashData(shared);
            encrypted = aes.EncryptEcb(login, PaddingMode.None);
        }

        CryptographicOperations.ZeroMemory(login);
        CryptographicOperations.ZeroMemory(shared);
        CryptographicOperations.ZeroMemory(secret);

        return [..encrypted, ..publicKey];
    }

    //UTF-8, at most 63 bytes of it, as noVNC and Apple's clients send it, ended by a NUL.
    private static void WriteField(byte[] login, int offset, string value) {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? String.Empty);
        int length = Math.Min(bytes.Length, ARD_FIELD - 1);
        bytes.AsSpan(0, length).CopyTo(login.AsSpan(offset));
        login[offset + length] = 0;
        CryptographicOperations.ZeroMemory(bytes);
    }

    private static byte[] BigEndian(BigInteger value, int length) {
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length == length) return bytes;

        byte[] padded = new byte[length];
        bytes.CopyTo(padded, length - bytes.Length);
        return padded;
    }
}
