// Virtual files: FILEGROUPDESCRIPTORW + FileContents (https://learn.microsoft.com/windows/win32/shell/clipboard#cfstr_filedescriptor).
namespace ClipFox.Core;

/// <summary>One FILEDESCRIPTORW entry (name as offered by the source app, unsanitised).</summary>
public sealed record VirtualFileEntry(int Index, string Name, bool IsDirectory, long? Size);

public static class FileGroupDescriptor
{
    public const int MaxDescriptorBytes = 4 * 1024 * 1024;
    public static List<VirtualFileEntry> Parse(byte[] data, Action<string>? note = null) => [];
}
