using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace VirtualPathCore.Tests;

/// <summary>Static wiring checks for the in-app workspace tab host (Scene + tool pages) that replaced the separate tool windows.</summary>
public class WorkspaceTabsWiringTests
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
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void MainWindow_HostsPersistentWorkspaceTabStrip_AndFullPageToolHost()
    {
        string xaml = Read("VirtualPathCore", "Views", "MainWindow.axaml");
        string code = Read("VirtualPathCore", "Views", "MainWindow.axaml.cs");

        // Row layout: title bar (0) | workspace tabs (1) | toolbar (2) | workspace (3) | dock (4) | status (5).
        Assert.Contains("<Grid x:Name=\"RootGrid\" RowDefinitions=\"Auto,Auto,Auto,*,Auto,Auto\">", xaml);
        Assert.Contains("x:Name=\"WorkspaceTabStrip\" Grid.Row=\"1\" Grid.ColumnSpan=\"4\"", xaml);
        Assert.Contains("x:Name=\"WorkspaceTabItems\"", xaml);
        Assert.Contains("<ScrollViewer HorizontalScrollBarVisibility=\"Auto\" VerticalScrollBarVisibility=\"Disabled\">", xaml);
        Assert.Contains("x:Name=\"ToolPagesHost\" Grid.Row=\"2\" Grid.RowSpan=\"4\" Grid.ColumnSpan=\"4\" ZIndex=\"20\"", xaml);
        Assert.Contains("x:Name=\"ToolPageLayer\"", xaml);
        Assert.Contains("x:Name=\"ToolbarBorder\" Grid.Row=\"2\" Grid.ColumnSpan=\"4\"", xaml);
        Assert.Contains("x:Name=\"SidebarBorder\" Grid.Row=\"3\" Grid.Column=\"0\"", xaml);
        Assert.Contains("x:Name=\"ContentBorder\" Grid.Row=\"3\" Grid.Column=\"2\"", xaml);
        Assert.Contains("x:Name=\"PropertiesBorder\" Grid.Row=\"3\" Grid.Column=\"3\"", xaml);

        // Host sits below the tab strip and above the toolbar/workspace/dock/status when a tool tab is active.
        Assert.True(xaml.IndexOf("x:Name=\"WorkspaceTabStrip\"", StringComparison.Ordinal)
                    < xaml.IndexOf("x:Name=\"ToolPagesHost\"", StringComparison.Ordinal));
        Assert.True(xaml.IndexOf("x:Name=\"ToolPagesHost\"", StringComparison.Ordinal)
                    > xaml.IndexOf("Height=\"30\" Padding=\"14,0\"", StringComparison.Ordinal));

        foreach (string expected in new[]
                 {
                     "RebuildWorkspaceTabs()",
                     "ActivateWorkspaceTab(",
                     "CloseWorkspaceTab(",
                     "CloseAllWorkspaceTabs()",
                     "OpenToolTab(",
                     "ToolPageLayer.Children.Add(page)",
                     "ToolPagesHost.IsVisible = !sceneActive",
                     "private const string SceneTabId = \"scene\"",
                     "AddWorkspaceTabVisual(SceneTabId, \"WorkspaceTabScene\", \"IconCube\", closeable: false)",
                     "loc[\"WorkspaceCloseTab\"]",
                     "if (_activeWorkspaceTabId != \"scene\" && e.KeyModifiers != KeyModifiers.Control)"
                 })
            Assert.Contains(expected, code);

        Assert.Contains("OpenToolTab(\"virtual-camera\", \"ToolVirtualCamera\", \"IconCamera\", () => new VirtualCameraView())", code);
        Assert.Contains("OpenToolTab(\"node-graph\", \"ToolNodeGraph\", \"IconNodes\", () => new NodeGraphView())", code);
        Assert.Contains("OpenToolTab(\"industrial-scene\", \"ToolIndustrialScene\", \"IconFactory\", () => new IndustrialSceneView())", code);
        Assert.Contains("OpenToolTab(\"plc-simulation\", \"ToolPlcSimulation\", \"IconPlay\", () => new PlcSimulationView())", code);
        Assert.Contains("OpenToolTab(\"plc-ai-studio\", \"ToolPlcAiStudio\", \"IconSliders\", () => new PlcAiStudioView())", code);
    }

    [Fact]
    public void ToolMenuEntries_OpenInAppTabs_InsteadOfSeparateWindows()
    {
        string code = Read("VirtualPathCore", "Views", "MainWindow.axaml.cs");
        foreach (string oldWindow in new[]
                 {
                     "new VirtualCameraWindow", "new NodeGraphWindow", "new IndustrialSceneWindow",
                     "new PlcSimulationWindow", "new PlcAiStudioWindow",
                     "_nodeGraphWindow"
                 })
            Assert.DoesNotContain(oldWindow, code);

        // Each Tools-menu handler routes through OpenToolTab.
        foreach (string handler in new[] { "OpenVirtualCamera", "OpenNodeGraph", "OpenIndustrialScene", "OpenPlcSimulation", "OpenPlcAiStudio" })
        {
            int start = code.IndexOf($"private void {handler}(object? sender, RoutedEventArgs e)", StringComparison.Ordinal);
            Assert.True(start >= 0, "Missing tool handler " + handler);
            int end = code.IndexOf(';', start);
            string body = code.Substring(start, end - start);
            Assert.Contains("OpenToolTab(", body);
        }

        // Closing a tab runs the page lifecycle hook and removes it from the host layer.
        Assert.Contains("page.OnPageHidden();", code);
        Assert.Contains("page.OnPageClosed();", code);
        Assert.Contains("ToolPageLayer.Children.Remove(tab.Page);", code);
    }

    [Theory]
    [InlineData("VirtualCameraView", "virtual-camera")]
    [InlineData("NodeGraphView", "node-graph")]
    [InlineData("IndustrialSceneView", "industrial-scene")]
    [InlineData("PlcSimulationView", "plc-simulation")]
    [InlineData("PlcAiStudioView", "plc-ai-studio")]
    public void ToolPages_AreUserControlsImplementingWorkspacePage(string viewName, string _)
    {
        string xamlPath = Path.Combine(RepoRoot(), "VirtualPathCore", "Views", viewName + ".axaml");
        string codePath = Path.Combine(RepoRoot(), "VirtualPathCore", "Views", viewName + ".axaml.cs");
        Assert.True(File.Exists(xamlPath), "Missing view XAML " + viewName);
        Assert.True(File.Exists(codePath), "Missing view code-behind " + viewName);

        string xaml = File.ReadAllText(xamlPath);
        Assert.Contains("<UserControl", xaml);
        Assert.DoesNotContain("<Window", xaml);
        Assert.DoesNotContain("<components:DialogTitleBar", xaml);
        Assert.DoesNotContain("WindowStartupLocation", xaml);
        Assert.DoesNotContain("ExtendClientArea", xaml);

        string code = File.ReadAllText(codePath);
        Assert.Contains($"public partial class {viewName} : UserControl, IWorkspacePage", code);
        Assert.Contains("public void OnPageOpened()", code);
        Assert.Contains("public void OnPageClosed()", code);
        Assert.DoesNotMatch(@"async\s+void\s+[A-Za-z_][A-Za-z0-9_]*\s*\(", code);
        Assert.DoesNotContain(".Wait()", code);
    }

    [Fact]
    public void LegacyStandaloneToolWindowFiles_AreRemoved()
    {
        foreach (string oldName in new[]
                 {
                     "VirtualCameraWindow", "NodeGraphWindow", "IndustrialSceneWindow", "PlcSimulationWindow", "PlcAiStudioWindow"
                 })
        {
            Assert.False(File.Exists(Path.Combine(RepoRoot(), "VirtualPathCore", "Views", oldName + ".axaml")), oldName + ".axaml still exists");
            Assert.False(File.Exists(Path.Combine(RepoRoot(), "VirtualPathCore", "Views", oldName + ".axaml.cs")), oldName + ".axaml.cs still exists");
        }
        Assert.True(File.Exists(Path.Combine(RepoRoot(), "VirtualPathCore", "Views", "IWorkspacePage.cs")));
        string contract = File.ReadAllText(Path.Combine(RepoRoot(), "VirtualPathCore", "Views", "IWorkspacePage.cs"));
        foreach (string member in new[] { "void OnPageOpened();", "void OnPageClosed();", "void OnPageShown();", "void OnPageHidden();" })
            Assert.Contains(member, contract);
    }

    [Fact]
    public void WorkspaceTabLocalizationKeys_ExistInBothDictionaries()
    {
        foreach (string languageFile in new[] { "Strings.en.axaml", "Strings.zh-CN.axaml" })
        {
            XDocument doc = XDocument.Load(Path.Combine(RepoRoot(), "VirtualPathCore", "Resources", "Localization", languageFile));
            var entries = doc.Root!.Elements()
                .Where(e => e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) != null)
                .ToDictionary(
                    e => e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Value,
                    e => e.Value,
                    StringComparer.Ordinal);
            foreach (string key in new[] { "WorkspaceTabScene", "WorkspaceCloseTab" })
                Assert.True(entries.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value), $"{languageFile} is missing {key}");
        }
    }
}
