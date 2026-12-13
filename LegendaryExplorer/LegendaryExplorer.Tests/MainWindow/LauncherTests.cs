using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using LegendaryExplorer.MainWindow;
using LegendaryExplorer.SharedUI.Interfaces;
using LegendaryExplorer.Tools.LevelEditor;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorer.Tests.MainWindow;

/// <summary>
/// Exercises launcher selection and shutdown without loading user settings or opening a game.
/// WPF controls and window ownership require an STA thread.
/// </summary>
[STATestClass]
public class LauncherTests
{
    [TestMethod]
    public void Search_ExactNameWinsOverEarlierFuzzyMatches()
    {
        var conditionals = new Tool { name = "Conditionals Editor", tags = ["plot"], open = () => { } };
        var package = new Tool { name = "Package Editor", tags = ["pcc"], open = () => { } };
        var tools = new[] { conditionals, package };

        var results = LEXMainWindow.SearchTools(tools, "package  EDITOR", out var selected);

        Assert.AreSame(package, selected);
        CollectionAssert.AreEquivalent(tools, results);
    }

    [TestMethod]
    public void Search_AnyWordCanMatchATagOrMisspelledName()
    {
        var package = new Tool { name = "Package Editor", tags = ["pcc"], open = () => { } };
        var sound = new Tool { name = "Sound Explorer", tags = ["wwise"], open = () => { } };
        var unavailable = new Tool { name = "Package Explorer", tags = ["pcc"] };

        var results = LEXMainWindow.SearchTools([package, sound, unavailable], "pcc explorerr", out var selected);

        Assert.IsNull(selected);
        CollectionAssert.AreEquivalent(new[] { package, sound }, results);
    }

    [TestMethod]
    public void Scrolling_KeepsEnterOnAVisibleTool()
    {
        // One wheel step hides the first row. A tool still in view keeps its selection.
        Assert.AreEqual(4, ToolPanel.VisibleToolIndex(0, 1, 4, 33));
        Assert.AreEqual(7, ToolPanel.VisibleToolIndex(3, 1, 4, 33));
        Assert.AreEqual(8, ToolPanel.VisibleToolIndex(8, 1, 4, 33));
        Assert.AreEqual(15, ToolPanel.VisibleToolIndex(19, 0, 4, 33));
    }

    [TestMethod]
    public void Paging_PreviousReturnsToThePageBeforeThePartiallyFilledLastPage()
    {
        // 33 tools span nine rows. The final four-row viewport starts on row five (zero-based).
        int second = ToolPanel.PageStart(0, 1, 4, 5);
        int last = ToolPanel.PageStart(second, 1, 4, 5);
        Assert.AreEqual(4, second);
        Assert.AreEqual(5, last);
        Assert.AreEqual(second, ToolPanel.PageStart(last, -1, 4, 5));
        Assert.AreEqual(0, ToolPanel.PageStart(second, -1, 4, 5));
    }

    [TestMethod]
    public void Shutdown_OwnedEditorCanCancelBeforeItsOwnerCloses()
    {
        var windows = new List<Window>();
        var owner = Track(windows, new Window());
        var child = Track(windows, new Window { Owner = owner });
        bool veto = true;
        child.Closing += (_, e) => e.Cancel = veto;

        Assert.IsFalse(LEXMainWindow.TryCloseToolWindows(() => windows));
        Assert.AreEqual(2, windows.Count);
        veto = false;
        Assert.IsTrue(LEXMainWindow.TryCloseToolWindows(() => windows));
        Assert.AreEqual(0, windows.Count);
    }

    [TestMethod]
    public void Shutdown_TerrainEditorIsClosedByItsOwnerAfterConfirmation()
    {
        // Terrain Editor cancels a direct Close to preserve its state for reopening.
        Assert.IsTrue(typeof(ICloseWithOwner).IsAssignableFrom(typeof(TerrainEditorWindow)));
        var windows = new List<Window>();
        var editor = Track(windows, new Window());
        var terrain = new PersistentWindow { Owner = editor };
        Track(windows, terrain);
        bool veto = true;
        editor.Closing += (_, e) =>
        {
            if (veto)
                e.Cancel = true;
            else
                terrain.CloseForGood();
        };

        Assert.IsFalse(LEXMainWindow.TryCloseToolWindows(() => windows));
        Assert.AreEqual(2, windows.Count);
        Assert.AreEqual(0, terrain.CloseAttempts);
        veto = false;
        Assert.IsTrue(LEXMainWindow.TryCloseToolWindows(() => windows));
        Assert.AreEqual(1, terrain.CloseAttempts);
        Assert.AreEqual(0, windows.Count);
    }

    [TestMethod]
    public void Shutdown_NewWindowOpenedByCloseHandlerStopsShutdown()
    {
        var windows = new List<Window>();
        var editor = Track(windows, new Window());
        editor.Closed += (_, _) => Track(windows, new Window());

        Assert.IsFalse(LEXMainWindow.TryCloseToolWindows(() => windows));
        Assert.AreEqual(1, windows.Count);
        Assert.IsTrue(LEXMainWindow.TryCloseToolWindows(() => windows));
    }

    // Create real WPF ownership relationships without displaying the windows.
    private static Window Track(List<Window> windows, Window window)
    {
        new WindowInteropHelper(window).EnsureHandle();
        windows.Add(window);
        window.Closed += (_, _) => windows.Remove(window);
        return window;
    }

    private sealed class PersistentWindow : Window, ICloseWithOwner
    {
        private bool closing;
        public int CloseAttempts { get; private set; }

        public void CloseForGood()
        {
            closing = true;
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            CloseAttempts++;
            e.Cancel = !closing;
            base.OnClosing(e);
        }
    }
}
