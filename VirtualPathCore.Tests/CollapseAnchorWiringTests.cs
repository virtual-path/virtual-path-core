using System;
using System.IO;
using VirtualPathCore.Services;

namespace VirtualPathCore.Tests;

/// <summary>
/// Regression checks for the "collapse button must stay where it was" rule: sidebar, toolbar, menu bar and the
/// sidebar section accordions keep their toggle anchors at fixed coordinates when expanded or collapsed.
/// </summary>
public class CollapseAnchorWiringTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "VirtualPathCore", "Views")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

    [Fact]
    public void SidebarCollapseAndRailExpand_ShareTheSameFixedAnchor()
    {
        string main = Read("VirtualPathCore", "Views", "MainWindow.axaml");
        string mainCode = Read("VirtualPathCore", "Views", "MainWindow.axaml.cs");

        // Sidebar header uses 8 px padding; the collapse button is the first (left) 30x30 control.
        int sidebar = main.IndexOf("x:Name=\"SidebarBorder\"", StringComparison.Ordinal);
        int collapse = main.IndexOf("x:Name=\"SidebarCollapseButton\"", StringComparison.Ordinal);
        int rail = main.IndexOf("x:Name=\"SidebarRail\"", StringComparison.Ordinal);
        int expand = main.IndexOf("x:Name=\"SidebarExpandButton\"", StringComparison.Ordinal);
        Assert.True(sidebar >= 0 && collapse > sidebar && rail > collapse && expand > rail);

        string sidebarHeader = main.Substring(sidebar, collapse - sidebar + 260);
        Assert.Contains("Padding=\"8\"", sidebarHeader);
        Assert.Contains("x:Name=\"SidebarCollapseButton\" Grid.Column=\"0\" Classes=\"icon\" Width=\"30\" Height=\"30\" MinHeight=\"30\" Padding=\"0\"", main);
        Assert.Contains("HorizontalAlignment=\"Left\" VerticalAlignment=\"Top\"", main.Substring(collapse, 260));
        Assert.Contains("x:Name=\"SidebarExpandButton\" Classes=\"icon\" Width=\"30\" Height=\"30\" MinHeight=\"30\" Padding=\"0\" Margin=\"8,8,0,0\"", main);
        Assert.Contains("HorizontalAlignment=\"Left\" VerticalAlignment=\"Top\" Click=\"ExpandSidebarFromRail\"", main);

        // Rail width = 8 px offset + 30 px button + 8 px offset, so the expand button lands on the exact same pixel
        // column/row as the collapse button it replaced.
        Assert.Equal(46, WorkspaceLayoutState.SidebarRailWidth);
        var layout = new WorkspaceLayoutState();
        layout.SetScenePaneOpen(false);
        Assert.Equal(46, layout.SidebarRailColumnWidth);
        Assert.Contains("RootGrid.ColumnDefinitions[1].Width = new GridLength(_layout.SidebarRailColumnWidth);", mainCode);
        Assert.Contains("SidebarCollapseButton", mainCode);
        Assert.Contains("SidebarExpandButton", mainCode);
        // The title-bar panel toggle remains a second fixed-location affordance.
        Assert.Contains("x:Name=\"ScenePaneToggle\"", main);
    }

    [Fact]
    public void ToolbarToggle_LivesOnlyInTheFixedTitleBarSlot_AndNeverMoves()
    {
        string main = Read("VirtualPathCore", "Views", "MainWindow.axaml");
        string mainCode = Read("VirtualPathCore", "Views", "MainWindow.axaml.cs");

        int titleBarEnd = main.IndexOf("x:Name=\"WorkspaceTabStrip\"", StringComparison.Ordinal);
        int toggle = main.IndexOf("x:Name=\"ToolbarPaneToggle\"", StringComparison.Ordinal);
        int toolbar = main.IndexOf("x:Name=\"ToolbarBorder\"", StringComparison.Ordinal);
        Assert.True(toggle > 0 && titleBarEnd > toggle, "ToolbarPaneToggle must live in the fixed title bar before the tab strip.");
        Assert.True(toolbar > titleBarEnd);

        // The old toolbar-end collapse button is gone; the title-bar button flips icon/tooltip in place.
        Assert.DoesNotContain("ToolbarCollapseButton", main);
        Assert.DoesNotContain("ToolbarCollapseButton", mainCode);
        Assert.Contains("x:Name=\"ToolbarToggleChevronUp\"", main);
        Assert.Contains("x:Name=\"ToolbarToggleChevronDown\"", main);
        Assert.Contains("ToolbarPaneToggle.IsVisible = true", mainCode);
        Assert.Contains("ToolbarToggleChevronUp.IsVisible = visible", mainCode);
        Assert.Contains("ToolbarToggleChevronDown.IsVisible = !visible", mainCode);
        Assert.Contains("string key = _layout.ToolbarVisible ? \"TipToolbarCollapse\" : \"TipToolbarExpand\";", mainCode);
        Assert.Contains("ToolTip.SetTip(ToolbarPaneToggle, L[key]);", mainCode);
        // Toolbar grid no longer reserves a trailing collapse-button column.
        Assert.Contains("<Grid ColumnDefinitions=\"*\" ColumnSpacing=\"4\">\n                <WrapPanel x:Name=\"ToolbarContent\"", main);
    }

    [Fact]
    public void MenuBarAnchor_PrecedesTheMenu_SoCollapseAndExpandShareOneSlot()
    {
        string menu = Read("VirtualPathCore", "Views", "Components", "AppMenu.axaml");
        string menuCode = Read("VirtualPathCore", "Views", "Components", "AppMenu.axaml.cs");

        int anchor = menu.IndexOf("Stable menu-bar anchor", StringComparison.Ordinal);
        int collapse = menu.IndexOf("x:Name=\"MenuCollapseButton\"", StringComparison.Ordinal);
        int hamburger = menu.IndexOf("x:Name=\"MenuHamburgerButton\"", StringComparison.Ordinal);
        int expand = menu.IndexOf("x:Name=\"MenuExpandButton\"", StringComparison.Ordinal);
        int topMenu = menu.IndexOf("<Menu x:Name=\"TopMenu\"", StringComparison.Ordinal);
        Assert.True(anchor >= 0 && collapse > anchor && hamburger > collapse && expand > hamburger);
        Assert.True(topMenu > expand, "The fixed toggle anchor must come before TopMenu so hiding the menu never moves it.");
        Assert.Contains("<Grid Width=\"56\" ColumnDefinitions=\"Auto,Auto\" VerticalAlignment=\"Center\">", menu);

        // Collapse and hamburger-Open occupy the exact same cell (column 0); Expand sits beside them in column 1.
        string collapseTag = menu.Substring(collapse, 150);
        string hamburgerTag = menu.Substring(hamburger, 150);
        string expandTag = menu.Substring(expand, 150);
        Assert.Contains("Grid.Column=\"0\"", collapseTag);
        Assert.Contains("Grid.Column=\"0\"", hamburgerTag);
        Assert.Contains("Grid.Column=\"1\"", expandTag);
        // All three are mutually exclusive by visibility only; nothing relocates them in code.
        Assert.Contains("TopMenu.IsVisible = !_menuCollapsed;", menuCode);
        Assert.Contains("MenuCollapseButton.IsVisible = !_menuCollapsed;", menuCode);
        Assert.Contains("MenuHamburgerButton.IsVisible = _menuCollapsed;", menuCode);
        Assert.Contains("MenuExpandButton.IsVisible = _menuCollapsed;", menuCode);
        Assert.DoesNotContain("Grid.SetColumn(Menu", menuCode);
    }

    [Fact]
    public void SidebarSectionHeaders_KeepTheirCoordinates_WhenSectionsCollapse()
    {
        string main = Read("VirtualPathCore", "Views", "MainWindow.axaml");
        string mainCode = Read("VirtualPathCore", "Views", "MainWindow.axaml.cs");

        // Scene tab: header | quick tools (auto, top-anchored) | tree (star) | actions. Collapsing either tree or
        // quick tools only hides content; the two toggle headers keep their rows.
        Assert.Contains("RowDefinitions=\"Auto,Auto,*,Auto\" IsVisible=\"{Binding IsSceneSidebarTab}\"", main);
        Assert.Contains("x:Name=\"SceneTreeSection\" Grid.Row=\"2\" RowDefinitions=\"Auto,*\"", main);
        int toolsBorder = main.IndexOf("<!-- Collapsible quick tools", StringComparison.Ordinal);
        Assert.True(toolsBorder > 0);
        Assert.Contains("<Border Grid.Row=\"1\" BorderThickness=\"0,0,0,1\"", main.Substring(toolsBorder, 460));
        Assert.Contains("x:Name=\"SceneSectionToggle\"", main);
        Assert.Contains("x:Name=\"ToolsSectionToggle\"", main);

        // Plant tab: fixed 3:2 star tracks. Collapsing a section hides it without resizing rows, so both section
        // toggle headers stay exactly where they were.
        Assert.Contains("x:Name=\"PlantTabGrid\" Grid.Row=\"1\" RowDefinitions=\"Auto,3*,Auto,2*\"", main);
        Assert.DoesNotContain("PlantTabGrid.RowDefinitions", mainCode);
        int apply = mainCode.IndexOf("private void ApplySidebarSections()", StringComparison.Ordinal);
        int applyEnd = mainCode.IndexOf("// ======================= Drag-resizable side panels", apply, StringComparison.Ordinal);
        string applyBody = mainCode.Substring(apply, applyEnd - apply);
        Assert.Contains("PlantTreeSection.IsVisible = plantOpen;", applyBody);
        Assert.Contains("PlantLibrarySection.IsVisible = libraryOpen;", applyBody);
        Assert.DoesNotContain("GridLength(0)", applyBody);

        // Scene quick tools is no longer bottom-docked (which used to push its own header down when collapsed).
        Assert.DoesNotContain("Grid.Row=\"2\" BorderThickness=\"0,1,0,0\" BorderBrush=\"{DynamicResource HairlineBrush}\">\n                    <StackPanel>\n                        <Grid Margin=\"8,8,10,6\"", main);
    }
}
