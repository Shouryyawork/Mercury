using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

[assembly: AssemblyTitle("Mercury Setup")]
[assembly: AssemblyDescription("Mercury for Windows 11 x64")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class Program
{
    private const string PackageName = "Foldwell.LocalDraft";
    private const string Publisher = "CN=Foldwell Local Draft";
    private const string FrameworkName = "Microsoft.VCLibs.140.00.UWPDesktop";
    private const string FrameworkPublisher = "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US";
    private const string FrameworkUrl = "https://aka.ms/Microsoft.VCLibs.x64.14.00.Desktop.appx";
    private const string EnrollArgument = "--confirm-publisher-enrollment";
    private const int Cancelled = 2;

    private static int Main(string[] args)
    {
        var interactiveMenu = args.Length == 0;
        try
        {
            int build;
            var buildNumber = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "");
            if (!Int32.TryParse(buildNumber as string, out build) || build < 22000 ||
                Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") != "AMD64")
                throw new InvalidOperationException("Mercury requires Windows 11 on an x64 PC.");

            using (var certificate = ReadPinnedCertificate())
            {
                if (args.Length == 1 && args[0] == EnrollArgument)
                    return EnrollCertificate(certificate);

                var name = interactiveMenu ? ChooseVariant() : args[0];
                var verifyOnly = args.Length == 2 && args[1] == "--verify-only";
                var variant = ReleasePayload.Variants.SingleOrDefault(item => item.Name == name);
                if (variant == null || (!verifyOnly && args.Length > 1))
                    throw new ArgumentException("Choose Full-Copilot, Full-Universal, Lite-Copilot or Lite-Universal.");
                Install(variant, certificate, verifyOnly);
                return 0;
            }
        }
        catch (OperationCanceledException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return Cancelled;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Mercury setup failed: " + ex.Message);
            return 1;
        }
        finally
        {
            if (interactiveMenu && !Console.IsInputRedirected)
            {
                Console.WriteLine("Press Enter to close Mercury Setup.");
                Console.ReadLine();
            }
        }
    }

    private static string ChooseVariant()
    {
        Console.WriteLine("Mercury Setup for Windows 11 x64");
        Console.WriteLine("1. Full Copilot   - local AI, Copilot key");
        Console.WriteLine("2. Full Universal - local AI, Ctrl+Alt+Space");
        Console.WriteLine("3. Lite Copilot   - no AI, Copilot key");
        Console.WriteLine("4. Lite Universal - no AI, Ctrl+Alt+Space");
        Console.Write("Choose 1-4 (Enter selects Lite Universal): ");
        var choice = Console.ReadLine();
        if (choice == null)
            throw new OperationCanceledException("No Mercury edition was selected.");
        int index;
        if (choice.Trim().Length == 0)
            choice = "4";
        if (!Int32.TryParse(choice, out index) || index < 1 || index > 4)
            throw new ArgumentException("Choose a number from 1 to 4.");
        return ReleasePayload.Variants[index - 1].Name;
    }

    private static X509Certificate2 ReadPinnedCertificate()
    {
        var certificate = new X509Certificate2(Convert.FromBase64String(ReleasePayload.Certificate));
        var now = DateTime.Now;
        if (certificate.Subject != Publisher || certificate.Issuer != Publisher || certificate.HasPrivateKey ||
            PackageVerification.Fingerprint(certificate) != ReleasePayload.CertificateSha256 ||
            now < certificate.NotBefore || now >= certificate.NotAfter)
        {
            certificate.Dispose();
            throw new InvalidDataException("The publisher certificate is invalid for today's date. Check your Windows clock and get the latest release.");
        }
        return certificate;
    }

    private static bool IsEnrolled(X509Certificate2 certificate)
    {
        using (var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine))
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, false)
                .Cast<X509Certificate2>().Any(match => PackageVerification.Fingerprint(match) == ReleasePayload.CertificateSha256);
        }
    }

    private static int EnrollCertificate(X509Certificate2 certificate)
    {
        using (var identity = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Windows administrator approval is required to add the publisher certificate.");
        if (IsEnrolled(certificate))
            return 0;
        var answer = MessageBox(IntPtr.Zero,
            "Add this self-signed certificate to Local Computer > Trusted People?\n\n" +
            "Publisher: " + Publisher + "\nSHA-256:\n" + ReleasePayload.CertificateSha256 + "\n\n" +
            "This PC will trust app packages signed with this certificate. Choose No if you do not recognize it.",
            "Mercury publisher certificate", 0x00010124); // Yes/No, default No, foreground
        if (answer != 6)
            return Cancelled;
        using (var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine))
        {
            store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            store.Add(certificate);
        }
        return 0;
    }

    private static void RequestPublisherTrust(X509Certificate2 certificate)
    {
        if (IsEnrolled(certificate))
            return;

        Console.WriteLine("This release uses a self-signed publisher: " + Publisher);
        Console.WriteLine("Certificate SHA-256: " + ReleasePayload.CertificateSha256);
        Console.WriteLine("Windows may ask for administrator approval. Compare the fingerprint in the confirmation dialog with the release notes before approving enrollment.");

        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    if (EnrollCertificate(certificate) == Cancelled)
                        throw new OperationCanceledException("Publisher trust was declined. Mercury setup stopped.");
                }
                else
                {
                    var launcher = Assembly.GetExecutingAssembly().Location;
                    using (File.OpenRead(launcher))
                    using (var helper = Process.Start(new ProcessStartInfo(launcher)
                    {
                        Arguments = EnrollArgument,
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = Environment.SystemDirectory,
                        WindowStyle = ProcessWindowStyle.Hidden
                    }))
                    {
                        helper.WaitForExit();
                        if (helper.ExitCode == Cancelled)
                            throw new OperationCanceledException("Publisher trust was declined. Mercury setup stopped.");
                        if (helper.ExitCode != 0)
                            throw new InvalidOperationException("The administrator helper could not add the verified certificate to Local Computer > Trusted People. Ask your Windows administrator about certificate policy.");
                    }
                }
            }
        }
        catch (Win32Exception ex)
        {
            if (ex.NativeErrorCode == 1223)
                throw new OperationCanceledException("Windows administrator approval was cancelled. Mercury setup stopped.");
            throw new InvalidOperationException("Windows could not start the certificate approval helper. Check with your Windows administrator. " + ex.Message, ex);
        }
        if (!IsEnrolled(certificate))
            throw new InvalidOperationException("Windows did not retain the certificate in Local Computer > Trusted People. Check the device's certificate policy.");
    }

    private static void Install(ReleaseVariant variant, X509Certificate2 certificate, bool verifyOnly)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MercurySetup-" + Guid.NewGuid().ToString("N")));
        var asset = "Mercury-" + variant.Name + "-Setup.msix";
        var path = Path.Combine(folder.FullName, asset);
        var frameworkPath = Path.Combine(folder.FullName, "Microsoft.VCLibs.x64.14.00.Desktop.appx");
        try
        {
            var manager = new PackageManager();
            var current = FindPackage(manager, PackageName, Publisher);
            var target = new Version(variant.Version);
            if (current != null && VersionOf(current) > ReleasePayload.HighestVersion && !verifyOnly)
                throw new InvalidOperationException("A newer Mercury release is installed. Get the latest Mercury Setup to switch editions.");

            Download(ReleasePayload.PackageBaseUrl + "/" + asset, path);
            using (var stream = File.OpenRead(path))
                if (PackageVerification.Sha256(stream) != variant.Sha256)
                    throw new InvalidDataException("The Mercury MSIX SHA-256 does not match this release. Download the latest setup from GitHub and retry.");
            VerifySigner(path, Publisher, ReleasePayload.CertificateSha256, !IsEnrolled(certificate));
            var manifest = PackageVerification.ReadManifest(path);
            VerifyIdentity(manifest, PackageName, Publisher, target, true);
            var dependencies = manifest.Element(manifest.Name.Namespace + "Dependencies");
            var framework = dependencies.Elements(dependencies.Name.Namespace + "PackageDependency").Single();
            if ((string)framework.Attribute("Name") != FrameworkName || (string)framework.Attribute("Publisher") != FrameworkPublisher)
                throw new InvalidDataException("The Mercury package declares an unexpected Windows framework.");
            var minimum = new Version((string)framework.Attribute("MinVersion"));
            Console.WriteLine("Verified " + asset + " (SHA-256 and signer).");
            if (verifyOnly)
                return;

            var installedFramework = FindPackage(manager, FrameworkName, FrameworkPublisher);
            var dependencyUris = new Uri[0];
            if (installedFramework == null || VersionOf(installedFramework) < minimum)
            {
                Download(FrameworkUrl, frameworkPath);
                VerifySigner(frameworkPath, FrameworkPublisher, null, false);
                VerifyIdentity(PackageVerification.ReadManifest(frameworkPath), FrameworkName, FrameworkPublisher, minimum, false);
                dependencyUris = new[] { new Uri(frameworkPath) };
                Console.WriteLine("Verified the Microsoft-signed Visual C++ Desktop framework.");
            }

            RequestPublisherTrust(certificate);
            RequireWindowsTrust(path, false);
            if (current != null && VersionOf(current) == target)
            {
                Console.WriteLine("Mercury " + variant.Name + " (" + target + ") is already installed.");
                return;
            }

            CloseMercury(current);
            Console.WriteLine("Installing Mercury " + variant.Name + " (" + target + ")...");
            var options = current != null && VersionOf(current) > target
                ? DeploymentOptions.ForceUpdateFromAnyVersion : DeploymentOptions.None;
            var operation = manager.AddPackageAsync(new Uri(path), dependencyUris, options);
            DeploymentResult result = null;
            try { result = operation.AsTask().GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                try { result = operation.GetResults(); }
                catch (Exception) { /* Windows returned only the activation HRESULT. */ }
                throw CreateDeploymentException(result, ex);
            }
            if (result.ExtendedErrorCode != null)
                throw CreateDeploymentException(result, result.ExtendedErrorCode);
            var installed = FindPackage(manager, PackageName, Publisher);
            if (installed == null || VersionOf(installed) != target || !installed.Status.VerifyIsOK())
                throw new InvalidOperationException("Windows did not register the expected Mercury package for this account.");
            Console.WriteLine("Mercury " + variant.Name + " (" + target + ") is installed. Open Mercury Desktop or Mercury Search from Start.");
        }
        finally
        {
            try
            {
                File.Delete(path);
                File.Delete(frameworkPath);
                folder.Delete();
            }
            catch (IOException ex) { Console.Error.WriteLine("Could not remove temporary setup downloads: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Console.Error.WriteLine("Could not remove temporary setup downloads: " + ex.Message); }
        }
    }

    private static void Download(string url, string path)
    {
        Console.WriteLine("Downloading " + Path.GetFileName(path) + "...");
        var curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        if (!File.Exists(curl))
            throw new FileNotFoundException("Windows' built-in curl.exe is unavailable. Ask your Windows administrator about restoring it.");
        using (var download = Process.Start(new ProcessStartInfo(curl)
        {
            Arguments = "--disable --fail --location --silent --show-error --proto =https --proto-redir =https " +
                "--connect-timeout 20 --max-time 900 --retry 2 --output \"" + path + "\" \"" + url + "\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        }))
        {
            var details = download.StandardError.ReadToEnd().Trim();
            download.WaitForExit();
            if (download.ExitCode != 0)
                throw new IOException("The download from " + new Uri(url).Host + " failed. Check your Internet connection and try the latest setup. " + details);
        }
    }

    private static void VerifySigner(string path, string publisher, string fingerprint, bool allowUnenrolled)
    {
        var actualFingerprint = PackageVerification.VerifySignedEnvelope(path, publisher);
        if (fingerprint != null && actualFingerprint != fingerprint)
            throw new InvalidDataException("The package signing certificate does not match the release fingerprint.");
        RequireWindowsTrust(path, allowUnenrolled);
    }

    private static void RequireWindowsTrust(string path, bool allowUnenrolled)
    {
        var status = PackageVerification.WindowsTrust(path);
        if (status != 0 && !(allowUnenrolled && status == PackageVerification.UntrustedRoot))
            throw new InvalidDataException("Windows could not verify the signature of " + Path.GetFileName(path) +
                " (0x" + status.ToString("X8") + "). Check the date and publisher trust policy, and get the latest setup.");
    }

    private static void VerifyIdentity(XElement manifest, string name, string publisher, Version version, bool exactVersion)
    {
        var identity = manifest.Element(manifest.Name.Namespace + "Identity");
        var actual = new Version((string)identity.Attribute("Version"));
        if ((string)identity.Attribute("Name") != name || (string)identity.Attribute("Publisher") != publisher ||
            (string)identity.Attribute("ProcessorArchitecture") != "x64" || actual < version || (exactVersion && actual != version))
            throw new InvalidDataException("Unexpected Windows package name, publisher, architecture or version: " + name + ".");
    }

    private static Package FindPackage(PackageManager manager, string name, string publisher)
    {
        return manager.FindPackagesForUser(String.Empty, name, publisher)
            .Where(package => package.Id.Architecture == Windows.System.ProcessorArchitecture.X64)
            .OrderByDescending(VersionOf).FirstOrDefault();
    }

    private static Version VersionOf(Package package)
    {
        var version = package.Id.Version;
        return new Version(version.Major, version.Minor, version.Build, version.Revision);
    }

    private static bool Confirm(string prompt)
    {
        Console.Write(prompt + " [y/N] ");
        return String.Equals(Console.ReadLine(), "y", StringComparison.OrdinalIgnoreCase);
    }

    private static void CloseMercury(Package package)
    {
        if (package == null)
            return;
        var location = package.InstalledLocation.Path;
        using (var self = Process.GetCurrentProcess())
        {
            var running = new[] { "Titanium", "Titanium.Search", "Titanium.Launcher" }
                .SelectMany(Process.GetProcessesByName).ToArray();
            try
            {
                var owned = running.Where(process => !process.HasExited && process.SessionId == self.SessionId &&
                    String.Equals(process.MainModule.FileName, Path.Combine(location, process.ProcessName + ".exe"),
                    StringComparison.OrdinalIgnoreCase)).ToArray();
                if (owned.Length == 0)
                    return;
                Console.WriteLine("Save notes and Search replies and finish any recording before switching.");
                if (!Confirm("Close Mercury Desktop and stop resident Search?"))
                    throw new OperationCanceledException("Upgrade cancelled. Mercury was left running.");
                foreach (var desktop in owned.Where(process => process.ProcessName == "Titanium"))
                    if (!desktop.HasExited && (!desktop.CloseMainWindow() || !desktop.WaitForExit(30000)))
                        throw new InvalidOperationException("Mercury Desktop is still open. Finish saving, close it, and try again.");
                foreach (var search in owned.Where(process => process.ProcessName != "Titanium"))
                    if (!search.HasExited)
                    {
                        search.Kill();
                        if (!search.WaitForExit(10000))
                            throw new InvalidOperationException("Mercury Search is still running. Exit Search and try again.");
                    }
            }
            finally
            {
                foreach (var process in running)
                    process.Dispose();
            }
        }
    }

    private static string DeploymentError(uint code)
    {
        switch (code)
        {
            case 0x800b0109: return "Windows rejected the publisher certificate. Check the system clock and contact your Windows administrator.";
            case 0x80073d01:
            case 0x800704ec:
            case 0x80070241: return "Windows security policy blocked Mercury. Ask your administrator whether this publisher is allowed.";
            case 0x80073cf3: return "Windows found a package conflict or missing framework. Send the details below to Mercury support before removing anything.";
            case 0x80073d02: return "Mercury or its framework is still in use. Save your work, close Mercury and retry.";
            default: return "Windows could not install Mercury. Use the error and activity ID below when reporting the issue.";
        }
    }

    private static Exception CreateDeploymentException(DeploymentResult result, Exception error)
    {
        var code = unchecked((uint)((result == null ? null : result.ExtendedErrorCode) ?? error).HResult);
        var details = result == null ? error.Message : result.ErrorText + "\nActivity ID: " + result.ActivityId;
        return new InvalidOperationException(DeploymentError(code) + "\nWindows reported 0x" + code.ToString("X8") + ". " + details, error);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr window, string text, string caption, uint type);
}

internal sealed class ReleaseVariant
{
    internal readonly string Name, Version, Sha256;

    internal ReleaseVariant(string name, string version, string sha256)
    {
        Name = name;
        Version = version;
        Sha256 = sha256;
    }
}
