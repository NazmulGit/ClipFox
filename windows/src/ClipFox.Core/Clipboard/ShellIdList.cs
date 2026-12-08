// "Shell IDList Array" (CFSTR_SHELLIDLIST): a CIDA structure (https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-cida).
namespace ClipFox.Core;

public static class ShellIdList
{
    public const int MaxBytes = 4 * 1024 * 1024;
    public sealed record Result(List<string> Paths, int Total, int Unresolved);
    public static Result Resolve(byte[] cida, Func<byte[], string?> resolve) => new([], 0, 0);
}
