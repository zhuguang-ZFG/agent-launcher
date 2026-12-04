using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AgentLauncher.Windows;

public static class ClashProfileSecrets
{
    public const int MaxConfigBytes = 2 * 1024 * 1024;
    public static string Protect(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            if (bytes.Length is < 1 or > MaxConfigBytes) throw new InvalidDataException("代理配置为空或超过 2 MiB。");
            var encrypted = Transform(bytes, false);
            try { return "clash-v1:" + Convert.ToBase64String(encrypted); }
            finally { CryptographicOperations.ZeroMemory(encrypted); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string Unprotect(string value)
    {
        if (!value.StartsWith("clash-v1:", StringComparison.Ordinal) || value.Length > 3 * MaxConfigBytes) throw new InvalidDataException("代理密文格式无效。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value[9..]); } catch (FormatException) { throw new InvalidDataException("代理密文格式无效。"); }
        try
        {
            var plain = Transform(bytes, true);
            try { return new UTF8Encoding(false, true).GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Transform(byte[] input, bool decrypt)
    {
        var blob = new Blob { Length = input.Length, Data = Marshal.AllocHGlobal(input.Length) }; Blob output = default;
        var entropyBytes = Encoding.UTF8.GetBytes("AgentLauncher.Clash.Profile.v1");
        var entropy = new Blob { Length = entropyBytes.Length, Data = Marshal.AllocHGlobal(entropyBytes.Length) };
        try
        {
            Marshal.Copy(input, 0, blob.Data, input.Length); Marshal.Copy(entropyBytes, 0, entropy.Data, entropyBytes.Length);
            var ok = decrypt ? CryptUnprotectData(ref blob, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptProtectData(ref blob, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException("无法为当前 Windows 用户保护或解密代理配置。", new Win32Exception(Marshal.GetLastWin32Error()));
            if (output.Length is < 1 or > MaxConfigBytes + 16384) throw new CryptographicException("代理密文大小无效。");
            var result = new byte[output.Length]; Marshal.Copy(output.Data, result, 0, result.Length); return result;
        }
        finally
        {
            Marshal.Copy(new byte[blob.Length], 0, blob.Data, blob.Length); Marshal.FreeHGlobal(blob.Data); Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != IntPtr.Zero) { if (output.Length is > 0 and <= MaxConfigBytes + 16384) Marshal.Copy(new byte[output.Length], 0, output.Data, output.Length); _ = LocalFree(output.Data); }
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
