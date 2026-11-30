using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;

internal static class PackageVerification
{
    internal const uint UntrustedRoot = 0x800b0109;
    private static readonly Guid AuthenticodeAction = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

    internal static string Sha256(Stream stream)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    internal static string Fingerprint(X509Certificate2 certificate)
    {
        using (var bytes = new MemoryStream(certificate.RawData))
            return Sha256(bytes);
    }

    internal static XElement ReadManifest(string path)
    {
        using (var archive = ZipFile.OpenRead(path))
        using (var stream = OpenEntry(archive, "AppxManifest.xml"))
            return XElement.Load(stream);
    }

    internal static string VerifySignedEnvelope(string path, string publisher)
    {
        using (var archive = ZipFile.OpenRead(path))
        using (var entry = OpenEntry(archive, "AppxSignature.p7x"))
        using (var bytes = new MemoryStream())
        {
            // App package signatures have a four-byte PKCX header before the CMS object.
            var header = new byte[] { 0x50, 0x4b, 0x43, 0x58 };
            foreach (var value in header)
                if (entry.ReadByte() != value)
                    throw new InvalidDataException("The app package signature header is invalid.");
            entry.CopyTo(bytes);
            var cms = new SignedCms();
            cms.Decode(bytes.ToArray());
            if (cms.SignerInfos.Count != 1)
                throw new InvalidDataException("The app package does not have one primary signer.");
            cms.CheckSignature(true);
            using (var signer = cms.SignerInfos[0].Certificate)
            {
                if (signer == null || !String.Equals(signer.Subject, publisher, StringComparison.Ordinal))
                    throw new InvalidDataException("The app package signer is not the expected publisher.");
                return Fingerprint(signer);
            }
        }
    }

    private static Stream OpenEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        if (entry == null)
            throw new InvalidDataException("The app package is missing " + name + ".");
        return entry.Open();
    }

    internal static uint WindowsTrust(string path)
    {
        var file = new TrustFile { Size = Marshal.SizeOf(typeof(TrustFile)), Path = path };
        var pointer = Marshal.AllocHGlobal(file.Size);
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var data = new TrustData
            {
                Size = Marshal.SizeOf(typeof(TrustData)),
                UiChoice = 2, // WTD_UI_NONE
                UnionChoice = 1, // WTD_CHOICE_FILE
                File = pointer,
                StateAction = 1 // WTD_STATEACTION_VERIFY
            };
            var action = AuthenticodeAction;
            try { return unchecked((uint)WinVerifyTrust(new IntPtr(-1), ref action, ref data)); }
            finally
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
        }
        finally
        {
            Marshal.DestroyStructure(pointer, typeof(TrustFile));
            Marshal.FreeHGlobal(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        public int Size;
        public string Path;
        public IntPtr Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public IntPtr PolicyData, SipData;
        public int UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public int StateAction;
        public IntPtr StateData, UrlReference;
        public int ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);
}
