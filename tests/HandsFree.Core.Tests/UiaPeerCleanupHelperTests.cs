using System.Reflection;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HandsFree.App.Input;
using Xunit;

namespace HandsFree.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class UiaPeerCleanupHelperTests
{
    [Fact]
    public void ReflectionTargets_ResolveNonNullAgainstAvalonia11_3_12()
    {
        Type? unrealizedType = UiaPeerCleanupHelper.ResolvedUnrealizedSelectionPeerType;
        FieldInfo? ownerField = UiaPeerCleanupHelper.ResolvedUnrealizedSelectionOwnerField;
        List<string> missing = UiaPeerCleanupHelper.GetMissingReflectionTargets();

        Assert.NotNull(unrealizedType);
        Assert.Equal("UnrealizedSelectionPeer", unrealizedType!.Name);
        Assert.Equal(typeof(ComboBoxAutomationPeer), unrealizedType.DeclaringType);

        Assert.NotNull(ownerField);
        Assert.Equal("_owner", ownerField!.Name);
        Assert.Empty(missing);
    }

    [AvaloniaFact]
    public void ReleaseDetachedPeers_ClearsCachedPeersOnDetachedComboBoxSubtree()
    {
        var comboBox = new ComboBox
        {
            ItemsSource = new[] { "Option A", "Option B" },
            SelectedIndex = 0
        };
        var button = new Button { Content = "Detached Action" };
        var panel = new StackPanel();
        panel.Children.Add(comboBox);
        panel.Children.Add(button);

        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = panel
        };

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            AutomationPeer comboPeer = ControlAutomationPeer.CreatePeerForElement(comboBox);
            AutomationPeer buttonPeer = ControlAutomationPeer.CreatePeerForElement(button);
            Assert.NotNull(comboPeer);
            Assert.NotNull(buttonPeer);
            Assert.Same(comboPeer, ControlAutomationPeer.FromElement(comboBox));
            Assert.Same(buttonPeer, ControlAutomationPeer.FromElement(button));

            window.Content = null;
            Dispatcher.UIThread.RunJobs();

            UiaPeerCleanupHelper.ReleaseDetachedPeers(window, panel);

            Assert.Null(ControlAutomationPeer.FromElement(comboBox));
            Assert.Null(ControlAutomationPeer.FromElement(button));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ReleaseDetachedPeers_WithWin32AutomationLoaded_ReleasesDetachedAutomationNode()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string dll = Path.Combine(AppContext.BaseDirectory, "Avalonia.Win32.Automation.dll");
        if (!File.Exists(dll))
        {
            return;
        }

        Assembly asm = Assembly.LoadFrom(dll);
        var panel = new StackPanel();
        var btn = new Button { Content = "Detached Win32 UIA" };
        panel.Children.Add(btn);
        var window = new Window { Content = panel, Width = 300, Height = 200 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(btn);
            Type nodeType = asm.GetType("Avalonia.Win32.Automation.AutomationNode")!;
            object node = nodeType.GetMethod("GetOrCreate", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, [peer])!;

            panel.Children.Remove(btn);
            Dispatcher.UIThread.RunJobs();
            UiaPeerCleanupHelper.ReleaseDetachedPeers(window, panel);

            Assert.Null(nodeType.GetProperty("Peer")!.GetValue(node));
        }
        finally
        {
            window.Close();
        }
    }
}
