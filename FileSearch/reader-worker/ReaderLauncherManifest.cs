using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;

public static class ReaderLauncherManifest
{
    private static readonly IntPtr Manifest = new IntPtr(24);
    private static readonly IntPtr ProcessManifest = new IntPtr(1);
    private const ushort ManifestLanguage = 1033;
    private const string CodePageNamespace = "http://schemas.microsoft.com/SMI/2019/WindowsSettings";

    public static void SetUtf8(string launcher)
    {
        var document = Read(launcher);
        var names = new XmlNamespaceManager(document.NameTable);
        names.AddNamespace("assembly", "urn:schemas-microsoft-com:asm.v1");
        names.AddNamespace("application", "urn:schemas-microsoft-com:asm.v3");
        names.AddNamespace("settings", CodePageNamespace);
        var settings = document.SelectSingleNode(
            "/assembly:assembly/application:application/application:windowsSettings", names)
            ?? throw new InvalidDataException("The upstream Java launcher has no Windows settings manifest.");
        var codePage = settings.SelectSingleNode("settings:activeCodePage", names);
        if (codePage != null && codePage.InnerText == "UTF-8")
            return;
        if (codePage == null)
            codePage = settings.AppendChild(document.CreateElement("activeCodePage", CodePageNamespace));
        codePage.InnerText = "UTF-8";
        Write(launcher, Encoding.UTF8.GetBytes(document.OuterXml));
        var stagedCodePages = Read(launcher).GetElementsByTagName("activeCodePage", CodePageNamespace);
        if (stagedCodePages.Count != 1 || stagedCodePages[0].InnerText != "UTF-8")
            throw new InvalidDataException("The staged Java launcher did not retain its UTF-8 process code page.");
    }

    private static XmlDocument Read(string launcher)
    {
        const uint LoadAsDataFile = 0x00000002;
        IntPtr module = LoadLibraryExW(launcher, IntPtr.Zero, LoadAsDataFile);
        if (module == IntPtr.Zero)
            throw new Win32Exception();
        try
        {
            IntPtr resource = FindResourceExW(module, Manifest, ProcessManifest, ManifestLanguage);
            if (resource == IntPtr.Zero)
                throw new Win32Exception();
            uint size = SizeofResource(module, resource);
            if (size == 0 || size > 65536)
                throw new InvalidDataException("The upstream Java launcher manifest has an invalid size.");
            IntPtr data = LockResource(LoadResource(module, resource));
            if (data == IntPtr.Zero)
                throw new InvalidDataException("The Java launcher manifest could not be loaded.");
            var bytes = new byte[(int)size];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var document = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
            document.Load(reader);
            return document;
        }
        finally { FreeLibrary(module); }
    }

    private static void Write(string launcher, byte[] manifest)
    {
        IntPtr update = BeginUpdateResourceW(launcher, false);
        if (update == IntPtr.Zero)
            throw new Win32Exception();
        bool changed = UpdateResourceW(update, Manifest, ProcessManifest, ManifestLanguage, manifest, (uint)manifest.Length);
        int status = Marshal.GetLastWin32Error();
        if (!EndUpdateResourceW(update, !changed) && changed)
            throw new Win32Exception();
        if (!changed)
            throw new Win32Exception(status);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr FindResourceExW(IntPtr module, IntPtr type, IntPtr name, ushort language);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr BeginUpdateResourceW(string file, bool deleteExisting);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool UpdateResourceW(IntPtr update, IntPtr type, IntPtr name, ushort language, byte[] content, uint size);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool EndUpdateResourceW(IntPtr update, bool discard);
}
