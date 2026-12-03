using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Input;

internal static class UiaPeerCleanupHelper
{
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string LogCategory = "UiaPeerCleanup";
    private const int MaxLoggedCleanupFailures = 5;

    private static readonly FieldInfo? ControlAutomationPeerField = typeof(Control).GetField("_automationPeer", InstanceFlags);
    private static readonly FieldInfo? CapChildrenField = typeof(ControlAutomationPeer).GetField("_children", InstanceFlags);
    private static readonly FieldInfo? CapChildrenValidField = typeof(ControlAutomationPeer).GetField("_childrenValid", InstanceFlags);
    private static readonly FieldInfo? CapParentField = typeof(ControlAutomationPeer).GetField("_parent", InstanceFlags);
    private static readonly FieldInfo? CapParentValidField = typeof(ControlAutomationPeer).GetField("_parentValid", InstanceFlags);
    private static readonly MethodInfo? CapInvalidateChildrenMethod = typeof(ControlAutomationPeer).GetMethod("InvalidateChildren", InstanceFlags);
    private static readonly FieldInfo? ComboBoxSelectionField = typeof(ComboBoxAutomationPeer).GetField("_selection", InstanceFlags);
    private static readonly Type? UnrealizedSelectionPeerType = ResolveUnrealizedSelectionPeerType();
    private static readonly FieldInfo? UnrealizedSelectionOwnerField = UnrealizedSelectionPeerType?.GetField("_owner", InstanceFlags);
    private static readonly Type? WindowBaseAutomationPeerType = typeof(ControlAutomationPeer).Assembly.GetType("Avalonia.Automation.Peers.WindowBaseAutomationPeer");
    private static readonly FieldInfo? WindowBaseFocusField = WindowBaseAutomationPeerType?.GetField("_focus", InstanceFlags);
    private static readonly FieldInfo? PeerChildrenChangedField = typeof(AutomationPeer).GetField("ChildrenChanged", InstanceFlags);
    private static readonly FieldInfo? PeerPropertyChangedField = typeof(AutomationPeer).GetField("PropertyChanged", InstanceFlags);

    [ThreadStatic] private static HashSet<AutomationPeer>? t_detachedPeers;
    [ThreadStatic] private static List<(AutomationPeer Peer, object Node)>? t_snapshot;
    [ThreadStatic] private static List<(AutomationPeer Peer, object Node)>? t_detachedNodes;
    [ThreadStatic] private static List<(AutomationPeer Peer, object Node)>? t_attachedNodes;

    private static Win32UiaReflection? _win32Uia;
    private static int _reflectionDiagnosticsLogged;
    private static int _win32UiaMissingLogged;
    private static int _loggedCleanupFailures;

    internal static Type? ResolvedUnrealizedSelectionPeerType => UnrealizedSelectionPeerType;
    internal static FieldInfo? ResolvedUnrealizedSelectionOwnerField => UnrealizedSelectionOwnerField;

    internal static List<string> GetMissingReflectionTargets()
    {
        var missing = new List<string>();
        (object? Member, string Name)[] targets =
        [
            (ControlAutomationPeerField, "Control._automationPeer"),
            (CapChildrenField, "ControlAutomationPeer._children"),
            (CapChildrenValidField, "ControlAutomationPeer._childrenValid"),
            (CapParentField, "ControlAutomationPeer._parent"),
            (CapParentValidField, "ControlAutomationPeer._parentValid"),
            (CapInvalidateChildrenMethod, "ControlAutomationPeer.InvalidateChildren()"),
            (ComboBoxSelectionField, "ComboBoxAutomationPeer._selection"),
            (UnrealizedSelectionPeerType, "ComboBoxAutomationPeer+UnrealizedSelectionPeer"),
            (UnrealizedSelectionOwnerField, "UnrealizedSelectionPeer._owner"),
            (WindowBaseAutomationPeerType, "WindowBaseAutomationPeer"),
            (WindowBaseFocusField, "WindowBaseAutomationPeer._focus"),
            (PeerChildrenChangedField, "AutomationPeer.ChildrenChanged"),
            (PeerPropertyChangedField, "AutomationPeer.PropertyChanged")
        ];
        foreach ((object? member, string name) in targets)
        {
            if (member is null)
            {
                missing.Add(name);
            }
        }
        return missing;
    }

    private static Type? ResolveUnrealizedSelectionPeerType() =>
        typeof(ComboBoxAutomationPeer).GetNestedType("UnrealizedSelectionPeer", BindingFlags.Public | BindingFlags.NonPublic)
        ?? typeof(ControlAutomationPeer).Assembly.GetType("Avalonia.Automation.Peers.ComboBoxAutomationPeer+UnrealizedSelectionPeer")
        ?? typeof(ControlAutomationPeer).Assembly.GetType("Avalonia.Automation.Peers.UnrealizedSelectionPeer");

    internal static void ReleaseDetachedPeers(TopLevel root, Control? unloadedRoot)
    {
        if (root is null)
        {
            return;
        }
        if (Interlocked.Exchange(ref _reflectionDiagnosticsLogged, 1) == 0)
        {
            List<string> missing = GetMissingReflectionTargets();
            if (missing.Count > 0)
            {
                AppLog.Warn(LogCategory, $"Avalonia UIA peer cleanup is degraded; unresolved private members: {string.Join(", ", missing)}.");
            }
        }

        HashSet<AutomationPeer> detachedPeers = t_detachedPeers ??= new HashSet<AutomationPeer>(ReferenceEqualityComparer.Instance);
        List<(AutomationPeer Peer, object Node)> snapshot = t_snapshot ??= [];
        List<(AutomationPeer Peer, object Node)> detachedNodes = t_detachedNodes ??= [];
        List<(AutomationPeer Peer, object Node)> attachedNodes = t_attachedNodes ??= [];

        try
        {
            if (unloadedRoot is not null && IsDetachedControl(unloadedRoot, root))
            {
                TryCollectControlPeer(unloadedRoot, detachedPeers);
                foreach (Visual visual in unloadedRoot.GetVisualDescendants())
                {
                    if (visual is Control control)
                    {
                        TryCollectControlPeer(control, detachedPeers);
                    }
                }
            }

            if (GetControlPeer(root) is ControlAutomationPeer rootCap)
            {
                CleanupAttachedPeer(rootCap, detachedPeers, root);
            }

            Win32UiaReflection? uia = GetOrResolveWin32Uia();
            if (uia is not null && uia.FillNodesSnapshot(snapshot))
            {
                foreach ((AutomationPeer peer, object node) in snapshot)
                {
                    if (IsDetachedPeer(peer, root))
                    {
                        detachedPeers.Add(peer);
                        detachedNodes.Add((peer, node));
                    }
                    else
                    {
                        attachedNodes.Add((peer, node));
                    }
                }

                foreach ((AutomationPeer peer, object node) in detachedNodes)
                {
                    uia.ReleaseNode(peer, node);
                    ClearPeerLinks(peer);
                }
                foreach ((AutomationPeer peer, object node) in attachedNodes)
                {
                    if (peer is ControlAutomationPeer attachedCap && CleanupAttachedPeer(attachedCap, detachedPeers, root))
                    {
                        uia.RaiseChildrenChanged(node);
                    }
                }
            }

            foreach (AutomationPeer peer in detachedPeers)
            {
                ClearPeerLinks(peer);
            }
        }
        catch (Exception ex) when (Interlocked.Increment(ref _loggedCleanupFailures) <= MaxLoggedCleanupFailures)
        {
            AppLog.Warn(LogCategory, "Releasing detached UIA automation peers failed; continuing without cleanup.", ex);
        }
        catch (Exception) { }
        finally
        {
            detachedPeers.Clear();
            snapshot.Clear();
            detachedNodes.Clear();
            attachedNodes.Clear();
        }
    }

    private static bool CleanupAttachedPeer(ControlAutomationPeer attachedCap, HashSet<AutomationPeer> detachedPeers, TopLevel root)
    {
        bool childrenChanged = false;
        if (HasDetachedChild(attachedCap, detachedPeers, root))
        {
            CapChildrenField?.SetValue(attachedCap, null);
            CapInvalidateChildrenMethod?.Invoke(attachedCap, null);
            CapChildrenField?.SetValue(attachedCap, null);
            childrenChanged = true;
        }

        if (WindowBaseFocusField is not null
            && WindowBaseAutomationPeerType is not null
            && WindowBaseAutomationPeerType.IsInstanceOfType(attachedCap)
            && WindowBaseFocusField.GetValue(attachedCap) is Control focusedControl
            && IsDetachedControl(focusedControl, root))
        {
            WindowBaseFocusField.SetValue(attachedCap, null);
        }

        return childrenChanged;
    }

    private static AutomationPeer? GetControlPeer(Control control) =>
        ControlAutomationPeer.FromElement(control) ?? (ControlAutomationPeerField?.GetValue(control) as AutomationPeer);

    private static void TryCollectControlPeer(Control control, HashSet<AutomationPeer> detachedPeers)
    {
        if (GetControlPeer(control) is { } peer)
        {
            detachedPeers.Add(peer);
        }
        ControlAutomationPeerField?.SetValue(control, null);
    }

    private static bool IsDetachedControl(Control control, TopLevel root) =>
        !ReferenceEquals(control, root) && Avalonia.VisualTree.VisualExtensions.GetVisualRoot(control) is null;

    private static bool IsDetachedPeer(AutomationPeer peer, TopLevel root)
    {
        if (peer is ControlAutomationPeer cap)
        {
            return cap.Owner is null || IsDetachedControl(cap.Owner, root);
        }
        if (UnrealizedSelectionPeerType is not null && UnrealizedSelectionOwnerField is not null && UnrealizedSelectionPeerType.IsInstanceOfType(peer))
        {
            return UnrealizedSelectionOwnerField.GetValue(peer) is not ControlAutomationPeer ownerCap || ownerCap.Owner is null || IsDetachedControl(ownerCap.Owner, root);
        }
        return false;
    }

    private static bool HasDetachedChild(ControlAutomationPeer attachedCap, HashSet<AutomationPeer> detachedPeers, TopLevel root)
    {
        if (CapChildrenField?.GetValue(attachedCap) is not IReadOnlyList<AutomationPeer> children || children.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < children.Count; i++)
        {
            if (detachedPeers.Contains(children[i]) || IsDetachedPeer(children[i], root))
            {
                return true;
            }
        }
        return false;
    }

    private static void ClearPeerLinks(AutomationPeer peer)
    {
        if (peer is ControlAutomationPeer cap)
        {
            CapChildrenField?.SetValue(cap, null);
            CapChildrenValidField?.SetValue(cap, false);
            CapParentField?.SetValue(cap, null);
            CapParentValidField?.SetValue(cap, false);
            if (cap.Owner is Control owner && ControlAutomationPeerField is not null && ReferenceEquals(ControlAutomationPeerField.GetValue(owner), cap))
            {
                ControlAutomationPeerField.SetValue(owner, null);
            }
            if (ComboBoxSelectionField is not null && typeof(ComboBoxAutomationPeer).IsInstanceOfType(cap))
            {
                ComboBoxSelectionField.SetValue(cap, null);
            }
        }
        else if (UnrealizedSelectionPeerType is not null && UnrealizedSelectionOwnerField is not null && UnrealizedSelectionPeerType.IsInstanceOfType(peer))
        {
            UnrealizedSelectionOwnerField.SetValue(peer, null);
        }
    }

    private static Win32UiaReflection? GetOrResolveWin32Uia()
    {
        if (Volatile.Read(ref _win32Uia) is { } cached)
        {
            return cached;
        }
        Assembly? asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(static a => string.Equals(a.GetName().Name, "Avalonia.Win32.Automation", StringComparison.Ordinal));
        if (asm is null)
        {
            return null;
        }
        Win32UiaReflection? resolved = Win32UiaReflection.TryCreate(asm);
        if (resolved is not null)
        {
            Volatile.Write(ref _win32Uia, resolved);
        }
        else if (Interlocked.Exchange(ref _win32UiaMissingLogged, 1) == 0)
        {
            AppLog.Warn(LogCategory, "Avalonia.Win32.Automation loaded, but AutomationNode/s_nodes could not be resolved.");
        }
        return resolved;
    }

    private sealed class Win32UiaReflection(FieldInfo nodesField, MethodInfo? releaseMethod, MethodInfo? raiseChildrenChangedMethod, PropertyInfo? peerProperty, FieldInfo? peerBackingField)
    {
        private PropertyInfo? _entryKeyProp;
        private PropertyInfo? _entryValueProp;

        public static Win32UiaReflection? TryCreate(Assembly asm)
        {
            if (asm.GetType("Avalonia.Win32.Automation.AutomationNode") is not { } nodeType || nodeType.GetField("s_nodes", StaticFlags) is not { } nodesField)
            {
                return null;
            }
            return new Win32UiaReflection(
                nodesField,
                nodeType.GetMethod("Release", StaticFlags, [typeof(AutomationPeer)]),
                nodeType.GetMethod("RaiseChildrenChanged", InstanceFlags, Type.EmptyTypes),
                nodeType.GetProperty("Peer", InstanceFlags),
                nodeType.GetField("<Peer>k__BackingField", InstanceFlags));
        }

        public bool FillNodesSnapshot(List<(AutomationPeer Peer, object Node)> snapshot)
        {
            snapshot.Clear();
            object? raw = nodesField.GetValue(null);
            if (raw is IDictionary dict)
            {
                lock (dict)
                {
                    IDictionaryEnumerator e = dict.GetEnumerator();
                    while (e.MoveNext())
                    {
                        if (e.Key is AutomationPeer peer && e.Value is object node)
                        {
                            snapshot.Add((peer, node));
                        }
                    }
                }
                return snapshot.Count > 0;
            }
            if (raw is not IEnumerable table)
            {
                return false;
            }
            lock (table)
            {
                foreach (object? entry in table)
                {
                    if (entry is null)
                    {
                        continue;
                    }
                    Type t = entry.GetType();
                    _entryKeyProp ??= t.GetProperty("Key", BindingFlags.Public | BindingFlags.Instance);
                    _entryValueProp ??= t.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                    if (_entryKeyProp?.GetValue(entry) is AutomationPeer peer && _entryValueProp?.GetValue(entry) is object node)
                    {
                        snapshot.Add((peer, node));
                    }
                }
            }
            return snapshot.Count > 0;
        }

        public void ReleaseNode(AutomationPeer peer, object node)
        {
            DetachHandler(PeerPropertyChangedField, peer, node);
            DetachHandler(PeerChildrenChangedField, peer, node);
            releaseMethod?.Invoke(null, [peer]);
            if (peerBackingField is not null)
            {
                peerBackingField.SetValue(node, null);
            }
            else if (peerProperty is not null && peerProperty.CanWrite)
            {
                peerProperty.SetValue(node, null);
            }
        }

        private static void DetachHandler(FieldInfo? field, AutomationPeer peer, object node)
        {
            if (field?.GetValue(peer) is not Delegate current)
            {
                return;
            }
            Delegate? updated = current;
            foreach (Delegate d in current.GetInvocationList())
            {
                if (ReferenceEquals(d.Target, node))
                {
                    updated = Delegate.Remove(updated, d);
                }
            }
            if (!ReferenceEquals(updated, current))
            {
                field.SetValue(peer, updated);
            }
        }

        public void RaiseChildrenChanged(object node) => raiseChildrenChangedMethod?.Invoke(node, null);
    }
}
