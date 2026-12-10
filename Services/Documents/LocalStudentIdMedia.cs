using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using KoAkademyDesktop.Core.Branding;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// Opt-in workstation storage for a student's photo and signature. Files are bound to a
/// school/account scope, immutable student record, and media slot, and have no plaintext fallback.
/// </summary>
internal static class LocalStudentIdMedia
{
    internal const int MaxPhotoBytes = 12 * 1024 * 1024;
    internal const int MaxSignatureBytes = 3 * 1024 * 1024;
    private const int MaxDpapiOverhead = 64 * 1024;
    private const uint ForbidUi = 1;

    private static string WorkstationFolder
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(local))
                throw new IOException("The Windows local storage folder is unavailable.");
            return Path.Combine(local, BrandConfig.StorageFolder, "IdMaker", "StudentMedia");
        }
    }

    internal static Task<byte[]?> ReadAsync(string scope, string studentId, bool signature, CancellationToken ct = default) =>
        ReadCoreAsync(WorkstationFolder, scope, studentId, signature, ct);

    internal static Task SaveAsync(string scope, string studentId, bool signature, byte[] bytes, CancellationToken ct = default) =>
        SaveCoreAsync(WorkstationFolder, scope, studentId, signature, bytes, ct);

    internal static Task RemoveAsync(string scope, string studentId, bool signature, CancellationToken ct = default) =>
        RemoveCoreAsync(WorkstationFolder, scope, studentId, signature, ct);

    // Folder override only for the debug smoke test so it never reads real records.
    internal static async Task<byte[]?> ReadCoreAsync(string folder, string scope, string studentId, bool signature, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (path, entropy) = Locate(folder, scope, studentId, signature);
        var maxBytes = signature ? MaxSignatureBytes : MaxPhotoBytes;
        byte[] encrypted;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length <= 0 || stream.Length > maxBytes + MaxDpapiOverhead)
                throw new InvalidDataException("The saved ID image has an invalid file size.");
            encrypted = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(encrypted, ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        ct.ThrowIfCancellationRequested();
        var bytes = Transform(encrypted, entropy, encrypt: false, maxBytes);
        try
        {
            ValidateImage(bytes, maxBytes);
            ct.ThrowIfCancellationRequested();
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    internal static async Task SaveCoreAsync(string folder, string scope, string studentId, bool signature, byte[] bytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(bytes);
        var maxBytes = signature ? MaxSignatureBytes : MaxPhotoBytes;
        ValidateImage(bytes, maxBytes);
        var (path, entropy) = Locate(folder, scope, studentId, signature);
        var encrypted = Transform(bytes, entropy, encrypt: true, maxBytes + MaxDpapiOverhead);

        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                8192, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(encrypted, ct);
                await stream.FlushAsync(ct);
            }
            ct.ThrowIfCancellationRequested();
            // Same-directory atomic replacement; concurrent readers see either complete file.
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static Task RemoveCoreAsync(string folder, string scope, string studentId, bool signature, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (path, _) = Locate(folder, scope, studentId, signature);
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
        return Task.CompletedTask;
    }

    private static (string Path, byte[] Entropy) Locate(string folder, string scope, string studentId, bool signature)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 4096)
            throw new ArgumentException("An active school and account scope is required.", nameof(scope));
        if (string.IsNullOrWhiteSpace(studentId) || studentId.Length > 512)
            throw new ArgumentException("An immutable student record ID is required.", nameof(studentId));

        var slot = signature ? "signature" : "photo";
        var key = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"KoAkademy ID Maker media v1|{scope.Length}:{scope}|{studentId.Length}:{studentId}|{slot}"));
        try
        {
            var entropy = SHA256.HashData(key);
            var file = Convert.ToHexString(SHA256.HashData(entropy));
            return (Path.Combine(folder, file + ".dpapi"), entropy);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void ValidateImage(byte[] bytes, int maxBytes)
    {
        if (bytes.Length < 8 || bytes.Length > maxBytes)
            throw new InvalidDataException("The ID image exceeds its size limit or is empty.");
        ReadOnlySpan<byte> file = bytes;
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        ReadOnlySpan<byte> jpeg = [0xff, 0xd8, 0xff];
        if (!file.StartsWith(png) && !file.StartsWith(jpeg))
            throw new InvalidDataException("The ID image must be a PNG or JPEG.");
    }

    private static unsafe byte[] Transform(byte[] bytes, byte[] entropy, bool encrypt, int maxOutputBytes)
    {
        // Windows DPAPI CurrentUser scope by default (no CRYPTPROTECT_LOCAL_MACHINE);
        // bind ciphertext to this exact record/slot using optional entropy.
        var output = new DataBlob();
        try
        {
            fixed (byte* inputPtr = bytes, entropyPtr = entropy)
            {
                var input = new DataBlob { Size = bytes.Length, Data = (nint)inputPtr };
                var optionalEntropy = new DataBlob { Size = entropy.Length, Data = (nint)entropyPtr };
                var success = encrypt
                    ? CryptProtectData(in input, null, in optionalEntropy, 0, 0, ForbidUi, out output)
                    : CryptUnprotectData(in input, 0, in optionalEntropy, 0, 0, ForbidUi, out output);
                if (!success)
                    throw new CryptographicException("Windows could not protect or open the saved ID image.",
                        new Win32Exception(Marshal.GetLastWin32Error()));
            }
            if (output.Data == 0 || output.Size <= 0 || output.Size > maxOutputBytes)
                throw new CryptographicException("Windows returned an invalid ID image payload.");

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != 0)
            {
                if (output.Size > 0) CryptographicOperations.ZeroMemory(new Span<byte>((void*)output.Data, output.Size));
                _ = LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        internal int Size;
        internal nint Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(in DataBlob input, string? description, in DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(in DataBlob input, nint description, in DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
