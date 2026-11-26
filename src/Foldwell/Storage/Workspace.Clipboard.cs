using System.IO;
using System.Windows.Media.Imaging;

namespace Foldwell.Storage;

internal sealed partial class Workspace
{
    public (Guid Id, string Name) AttachClipboardImage(BitmapSource image)
    {
        const string name = "Pasted image.png";
        var attachments = Area("attachments");
        LocalFiles.RequirePlainPath(Root);
        LocalFiles.RequirePlainPath(attachments);
        var id = Guid.NewGuid();
        var directory = Directory.CreateDirectory(Path.Combine(attachments, id.ToString("N"))).FullName;
        LocalFiles.RequirePlainPath(directory);
        try
        {
            LocalFiles.AtomicWrite(Path.Combine(directory, name), false, output =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                encoder.Save(output);
            });
        }
        catch
        {
            try { Directory.Delete(directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return (id, name);
    }
}
