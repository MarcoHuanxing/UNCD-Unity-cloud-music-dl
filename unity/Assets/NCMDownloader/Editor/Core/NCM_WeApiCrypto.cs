using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace NCMDownloader
{
    /// <summary>
    /// NetEase Cloud Music WeAPI request cryptography (AES-128-CBC + RSA-1024 modular exponentiation),
    /// matching the encryption protocol used by codezjx/netease-cloud-music-dl.
    /// </summary>
    public static class NCMWeApiCrypto
    {
        private const string Nonce = "0CoJUm6Qyw8W8jud";
        private const string AesIv = "0102030405060708";
        private const string PubKeyHex = "010001";
        private const string ModulusHex =
            "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725" +
            "152b3ab17a876aea8a5aa76d2e417629ec4ee341f56135fccf695280104e0312" +
            "ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424" +
            "d813cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";

        private const string RandomCharset = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

        private static readonly BigInteger RsaExponent = ParseUnsignedBigEndianHex(PubKeyHex);
        private static readonly BigInteger RsaModulus = ParseUnsignedBigEndianHex(ModulusHex);

        public static KeyValuePair<string, string> Encrypt(string jsonPayload)
        {
            string secKey = CreateSecretKey(16);
            string first = AesEncrypt(jsonPayload ?? "{}", Nonce);
            string encText = AesEncrypt(first, secKey);
            string encSecKey = RsaEncrypt(secKey);
            return new KeyValuePair<string, string>(encText, encSecKey);
        }

        public static string CreateSecretKey(int length)
        {
            byte[] rnd = new byte[length];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(rnd);

            var sb = new StringBuilder(length);
            for (int i = 0; i < length; i++)
                sb.Append(RandomCharset[rnd[i] % RandomCharset.Length]);
            return sb.ToString();
        }

        private static string AesEncrypt(string plainText, string key)
        {
            byte[] data = Encoding.UTF8.GetBytes(plainText);
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.KeySize = 128;
                aes.BlockSize = 128;
                aes.Key = Encoding.ASCII.GetBytes(key);
                aes.IV = Encoding.ASCII.GetBytes(AesIv);

                using (var enc = aes.CreateEncryptor())
                {
                    byte[] cipher = enc.TransformFinalBlock(data, 0, data.Length);
                    return Convert.ToBase64String(cipher);
                }
            }
        }

        private static string RsaEncrypt(string secKey)
        {
            char[] chars = secKey.ToCharArray();
            Array.Reverse(chars);
            byte[] reversedAscii = Encoding.ASCII.GetBytes(chars);

            BigInteger m = ParseUnsignedBigEndianBytes(reversedAscii);
            BigInteger rs = BigInteger.ModPow(m, RsaExponent, RsaModulus);
            return ToBigEndianHex(rs, 256);
        }

        private static BigInteger ParseUnsignedBigEndianHex(string hex)
        {
            if (hex.Length % 2 != 0) hex = "0" + hex;
            byte[] bigEndian = new byte[hex.Length / 2];
            for (int i = 0; i < bigEndian.Length; i++)
                bigEndian[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return ParseUnsignedBigEndianBytes(bigEndian);
        }

        private static BigInteger ParseUnsignedBigEndianBytes(byte[] bigEndian)
        {
            // System.Numerics.BigInteger(byte[]) expects little-endian two's complement; append 0x00 to keep unsigned.
            byte[] littleEndian = new byte[bigEndian.Length + 1];
            for (int i = 0; i < bigEndian.Length; i++)
                littleEndian[i] = bigEndian[bigEndian.Length - 1 - i];
            littleEndian[bigEndian.Length] = 0;
            return new BigInteger(littleEndian);
        }

        private static string ToBigEndianHex(BigInteger value, int targetHexLength)
        {
            byte[] le = value.ToByteArray();
            var sb = new StringBuilder(le.Length * 2);
            for (int i = le.Length - 1; i >= 0; i--)
            {
                if (i == le.Length - 1 && le[i] == 0 && le.Length > 1) continue;
                sb.Append(le[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            string hex = sb.ToString().TrimStart('0');
            if (hex.Length == 0) hex = "0";
            return hex.Length < targetHexLength
                ? new string('0', targetHexLength - hex.Length) + hex
                : hex;
        }
    }
}
