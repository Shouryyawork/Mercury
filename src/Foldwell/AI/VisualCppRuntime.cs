using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Foldwell.Storage;

namespace Foldwell.AI;

internal static class VisualCppRuntime
{
    private const string DownloadUrl = "https://aka.ms/vc14/vc_redist.x64.exe";
    private static readonly string[] Libraries = ["msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll"];

    internal static bool RequiredFor(AiFeature feature) => feature == AiFeature.Concepts &&
        Libraries.Any(library => !Available(library));

    private static bool Available(string library)
    {
        if (File.Exists(Path.Combine(Environment.SystemDirectory, library))) return true;
        var handle = LoadPackagedLibrary(library, 0);
        if (handle == IntPtr.Zero) return false;
        NativeLibrary.Free(handle);
        return true;
    }

    internal static async Task InstallAsync(IProgress<string> progress, CancellationToken cancellation)
    {
        var parent = Path.Combine(App.AiFolder, "AI jobs");
        Directory.CreateDirectory(parent);
        LocalFiles.RequirePlainPath(parent);
        var directory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var installer = Path.Combine(directory, "vc_redist.x64.exe");
        try
        {
            progress.Report("Downloading the Microsoft Visual C++ runtime…");
            using var http = new HttpClient { MaxResponseContentBufferSize = 64 * 1024 * 1024 };
            var data = await http.GetByteArrayAsync(DownloadUrl, cancellation);
            await File.WriteAllBytesAsync(installer, data, cancellation);
            VerifyMicrosoftSignature(installer);
            cancellation.ThrowIfCancellationRequested();
            progress.Report("Complete the Microsoft runtime setup to continue…");
            var start = new ProcessStartInfo(installer) { UseShellExecute = true, Arguments = "/install /passive /norestart" };
            using var setup = Process.Start(start) ?? throw new IOException("Microsoft runtime setup did not start.");
            // Once launched, Windows Installer owns its transaction. Let it complete before cleaning the file.
            await setup.WaitForExitAsync();
            if (setup.ExitCode is 3010 or 1641) throw new IOException("Restart Windows to finish the runtime installation, then install Granite.");
            if (RequiredFor(AiFeature.Concepts)) throw new IOException($"Microsoft runtime setup did not complete (exit {setup.ExitCode}).");
            cancellation.ThrowIfCancellationRequested();
        }
        finally
        {
            if (File.Exists(installer)) File.Delete(installer);
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
    }

    private static void VerifyMicrosoftSignature(string path)
    {
        var filename = Marshal.StringToCoTaskMemUni(path);
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), FilePath = filename };
        var filePointer = Marshal.AllocCoTaskMem(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, filePointer, false);
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = filePointer };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0)
                throw new InvalidDataException("Windows could not verify the Microsoft runtime installer signature.");
            // This API extracts the embedded signing certificate from a PE file after Windows verifies it.
#pragma warning disable SYSLIB0057
            using var signed = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            using var cert = X509CertificateLoader.LoadCertificate(signed.GetRawCertData());
            if (!string.Equals(cert.GetNameInfo(X509NameType.SimpleName, false), "Microsoft Corporation", StringComparison.Ordinal))
                throw new InvalidDataException("The runtime installer was not signed by Microsoft.");
        }
        finally
        {
            Marshal.FreeCoTaskMem(filePointer);
            Marshal.FreeCoTaskMem(filename);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public IntPtr FilePath, Handle, Subject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyData, ClientData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData, Url;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadPackagedLibrary(string filename, uint reserved);
}
