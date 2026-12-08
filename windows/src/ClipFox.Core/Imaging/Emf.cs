// Enhanced metafiles (ENHMETAHEADER: https://learn.microsoft.com/windows/win32/api/wingdi/ns-wingdi-enhmetaheader).
namespace ClipFox.Core;

public static class Emf
{
    public const int MaxEmfBytes = 64 * 1024 * 1024;
    public sealed record Header(int Left, int Top, int Right, int Bottom, int Bytes);
    public static Header? Probe(byte[] emf) => null;
}
