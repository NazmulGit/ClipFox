using ClipFox.App.Services;
using ClipFox.Core;

namespace ClipFox.App.UI;

/// <summary>
/// The store query behind the Quick Paste list. Shared by the window and the self-test, so the test checks exactly
/// what the user sees after the popup opens.
/// </summary>
internal static class QuickPasteQuery
{
    public const int PageSize = 500;

    /// <param name="group">null = history (top level).</param>
    public static ClipFilter Build(long? group, string? searchText, UiSettings ui, AppSettings settings, int offset = 0)
    {
        var f = new ClipFilter
        {
            ParentId = group,
            ShowAllClipsInMainList = ui.ShowAllClipsInMainList,
            ShowGroupsInMainList = group is not null || ui.ShowGroupsInMainList,
            Limit = PageSize,
            Offset = offset,
        };
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            f.Search = new SearchQuery(searchText, settings.SearchQueryMode)
            {
                SearchFullText = ui.SearchFullText,
                SearchQuickPaste = ui.SearchQuickPasteText,
            };
        }
        return f;
    }
}
