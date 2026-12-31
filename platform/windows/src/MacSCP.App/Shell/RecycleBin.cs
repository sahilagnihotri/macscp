using System.IO;
using MacSCP.Core.Files;

namespace MacSCP.App.Shell;

/// <summary>Deletes to the Recycle Bin. Where there is none, such as on a network drive, Windows asks first.</summary>
public sealed class RecycleBin : ILocalRemover
{
    private const ushort Silent = 0x4, NoConfirmation = 0x10, AllowUndo = ShellOperation.AllowUndo, NoErrorUi = 0x400, WarnIfPermanent = 0x4000;

    public void RemoveFile(string path) => Remove(path);
    public void RemoveTree(string path) => Remove(path);

    private static void Remove(string path)
    {
        if (!ShellOperation.Run(ShellOperation.Delete, [path], null, Silent | NoConfirmation | AllowUndo | NoErrorUi | WarnIfPermanent))
            throw new IOException("Kept, because you chose not to delete it for good");
    }
}
