using System.Runtime.InteropServices;
using KoAkademyDesktop.Core.Branding;

namespace KoAkademyDesktop.Services.Shell;

public static class IdMakerShortcutService
{
    public const string LaunchArgument = "--id-maker";
    private const string ShortcutName = $"{BrandConfig.AppName} ID Maker";
    private const int NoPackage = 15700;
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkInterface = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid PersistFileInterface = new("0000010B-0000-0000-C000-000000000046");

    public static string CreateDesktopShortcut()
    {
        uint packageNameLength = 0;
        if (GetCurrentPackageFullName(ref packageNameLength, IntPtr.Zero) != NoPackage)
            throw new InvalidOperationException($"Create this shortcut from the unpackaged {BrandConfig.AppName} installer edition.");

        var executable = Environment.ProcessPath;
        if (executable is null || !Path.GetFileName(executable).Equals("KoAkademyDesktop.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Launch KoAkademyDesktop.exe directly before creating the shortcut.");

        return CreateShortcut(executable, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
    }

    // The internal seam allows the same ShellLink writer to be verified in a temporary folder.
    internal static string CreateShortcut(string executable, string desktop)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            !Path.IsPathFullyQualified(desktop) || !Directory.Exists(desktop))
            throw new InvalidOperationException("The application and desktop folder must both exist.");

        for (var index = 1; index <= 50; index++)
        {
            var name = index == 1 ? ShortcutName : $"{ShortcutName} ({index})";
            var target = Path.Combine(desktop, name + ".lnk");
            if (File.Exists(target))
            {
                if (HasTarget(target, executable)) return target;
                continue;
            }

            // Stage a fresh file and move it into place without replacing another shortcut.
            var temporary = Path.Combine(desktop, $".{Guid.NewGuid():N}.lnk");
            try
            {
                WriteFile(temporary, executable);
                File.Move(temporary, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target)) { }
            finally
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        throw new IOException("Could not reserve a desktop shortcut name without replacing an existing file.");
    }

    private static unsafe bool HasTarget(string shortcut, string executable)
    {
        IntPtr link = IntPtr.Zero;
        IntPtr persistence = IntPtr.Zero;
        try
        {
            link = CreateShellLink();
            persistence = QueryPersistFile(link);
            fixed (char* path = shortcut)
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, uint, int>)Method(persistence, 5))(persistence, path, 0));

            const int size = 32768;
            var target = new char[size];
            var arguments = new char[128];
            fixed (char* targetPtr = target, argumentPtr = arguments)
            {
                // SLGP_RAWPATH avoids resolving an existing shortcut or launching anything.
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int, IntPtr, uint, int>)Method(link, 3))(
                    link, targetPtr, target.Length, IntPtr.Zero, 0x4));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)Method(link, 10))(link, argumentPtr, arguments.Length));
            }
            var targetEnd = Array.IndexOf(target, '\0');
            var argsEnd = Array.IndexOf(arguments, '\0');
            return targetEnd > 0 && argsEnd > 0 &&
                target.AsSpan(0, targetEnd).Equals(executable, StringComparison.OrdinalIgnoreCase) &&
                arguments.AsSpan(0, argsEnd).SequenceEqual(LaunchArgument.AsSpan());
        }
        catch (COMException) { return false; }
        finally
        {
            Release(persistence);
            Release(link);
        }
    }

    private static unsafe void WriteFile(string shortcut, string executable)
    {
        var link = CreateShellLink();
        IntPtr persistence = IntPtr.Zero;
        try
        {
            var directory = Path.GetDirectoryName(executable)!;
            const string description = $"Open {BrandConfig.AppName} directly in ID Maker";
            fixed (char* executablePtr = executable, directoryPtr = directory, argumentsPtr = LaunchArgument,
                descriptionPtr = description, shortcutPtr = shortcut)
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)Method(link, 20))(link, executablePtr));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)Method(link, 9))(link, directoryPtr));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)Method(link, 11))(link, argumentsPtr));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)Method(link, 7))(link, descriptionPtr));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)Method(link, 17))(link, executablePtr, 0));
                persistence = QueryPersistFile(link);
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)Method(persistence, 6))(persistence, shortcutPtr, 1));
            }
        }
        finally
        {
            Release(persistence);
            Release(link);
        }
    }

    private static IntPtr CreateShellLink()
    {
        Check(CoCreateInstance(in ShellLinkClass, IntPtr.Zero, 1, in ShellLinkInterface, out var instance));
        return instance;
    }

    private static unsafe IntPtr QueryPersistFile(IntPtr link)
    {
        var iid = PersistFileInterface;
        IntPtr result;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Method(link, 0))(link, &iid, &result));
        return result;
    }

    private static unsafe void* Method(IntPtr pointer, int slot) => (*(void***)pointer)[slot];

    private static unsafe void Release(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
            _ = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Method(pointer, 2))(pointer);
    }

    private static void Check(int hresult)
    {
        if (hresult < 0) Marshal.ThrowExceptionForHR(hresult);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref uint length, IntPtr name);
}
