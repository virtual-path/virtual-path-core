namespace VirtualPathCore.Views;

/// <summary>
/// Lifecycle contract for pages hosted as tabs inside the main window workspace. Pages are created once when
/// their tab is first opened, kept alive while the user switches tabs, and notified when closed.
/// </summary>
public interface IWorkspacePage
{
    /// <summary>Called once when the tab is first shown (after the page is attached to the visual tree).</summary>
    void OnPageOpened();

    /// <summary>Called once when the tab is closed or the main window is closing.</summary>
    void OnPageClosed();

    /// <summary>Called every time the tab becomes the active workspace page.</summary>
    void OnPageShown();

    /// <summary>Called when another tab (or the Scene tab) becomes active.</summary>
    void OnPageHidden();
}
