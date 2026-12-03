using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Stavefall.App.Input;

/// <summary>Registers process-wide class handlers for UIA accessibility propagation and touch-keyboard invocation.</summary>
public static class UiaAccessibilityHelper
{
    private const ValidSpinDirections BothDirections = ValidSpinDirections.Increase | ValidSpinDirections.Decrease;
    private static int _initialized;
    private static readonly Lock TouchReleaseSync = new();
    private static readonly WeakReference<PointerReleasedEventArgs?> LastTouchReleaseArgs = new(null);

    /// <summary>Idempotently registers process-wide touch keyboard and UIA accessibility class handlers.</summary>
    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<NumericUpDown>(static (nud, e) => SyncNumericUpDownParts(nud, e.NameScope), handledEventsToo: true);
        AutomationProperties.NameProperty.Changed.AddClassHandler<NumericUpDown>(static (nud, _) => SyncNumericUpDownParts(nud, null));
        Spinner.ValidSpinDirectionProperty.Changed.AddClassHandler<ButtonSpinner>(OnButtonSpinnerValidSpinDirectionChanged);
        InputElement.PointerReleasedEvent.AddClassHandler<TextBox>(OnTextBoxPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        InputElement.PointerReleasedEvent.AddClassHandler<NumericUpDown>(OnNumericUpDownPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static void OnButtonSpinnerValidSpinDirectionChanged(ButtonSpinner spinner, AvaloniaPropertyChangedEventArgs e)
    {
        if (spinner.TemplatedParent is NumericUpDown { IsEnabled: true, IsReadOnly: false } && spinner.ValidSpinDirection != BothDirections)
        {
            spinner.ValidSpinDirection = BothDirections;
        }
    }

    private static void SyncNumericUpDownParts(NumericUpDown nud, INameScope? nameScope)
    {
        string? name = AutomationProperties.GetName(nud);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = nud.Name;
        }

        TextBox? innerTextBox = FindInnerTextBox(nud, nameScope);
        if (innerTextBox is not null && !string.IsNullOrWhiteSpace(name))
        {
            AutomationProperties.SetName(innerTextBox, name);
        }

        ButtonSpinner? spinner = nameScope?.Find<ButtonSpinner>("PART_Spinner") ?? nud.GetVisualDescendants().OfType<ButtonSpinner>().FirstOrDefault();
        if (spinner is not null && nud.IsEnabled && !nud.IsReadOnly && spinner.ValidSpinDirection != BothDirections)
        {
            spinner.ValidSpinDirection = BothDirections;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        foreach (RepeatButton btn in nud.GetVisualDescendants().OfType<RepeatButton>())
        {
            if (string.Equals(btn.Name, "PART_DecreaseButton", StringComparison.Ordinal))
            {
                AutomationProperties.SetName(btn, $"Decrease {name}");
            }
            else if (string.Equals(btn.Name, "PART_IncreaseButton", StringComparison.Ordinal))
            {
                AutomationProperties.SetName(btn, $"Increase {name}");
            }
        }
    }

    private static void OnTextBoxPointerReleased(TextBox textBox, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || !textBox.IsEffectivelyVisible || !textBox.IsEffectivelyEnabled || textBox.IsReadOnly || !TryBeginTouchKeyboardRelease(e))
        {
            return;
        }
        textBox.Focus(NavigationMethod.Pointer);
        TouchKeyboardService.TryShow(TopLevel.GetTopLevel(textBox));
    }

    private static void OnNumericUpDownPointerReleased(NumericUpDown nud, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || !nud.IsEffectivelyVisible || !nud.IsEffectivelyEnabled || nud.IsReadOnly)
        {
            return;
        }
        if (IsInsideAncestor<RepeatButton>(e.Source as Visual) || IsInsideAncestor<TextBox>(e.Source as Visual, static tb => tb.IsReadOnly) || !TryBeginTouchKeyboardRelease(e))
        {
            return;
        }

        TextBox? innerTextBox = FindInnerTextBox(nud, null);
        Control focusTarget = innerTextBox is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, IsReadOnly: false } ? innerTextBox : nud;
        focusTarget.Focus(NavigationMethod.Pointer);
        TouchKeyboardService.TryShow(TopLevel.GetTopLevel(nud));
    }

    private static TextBox? FindInnerTextBox(NumericUpDown nud, INameScope? nameScope) =>
        nameScope?.Find<TextBox>("PART_TextBox")
        ?? nud.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(static tb => string.Equals(tb.Name, "PART_TextBox", StringComparison.Ordinal))
        ?? nud.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();

    private static bool TryBeginTouchKeyboardRelease(PointerReleasedEventArgs e)
    {
        lock (TouchReleaseSync)
        {
            if (LastTouchReleaseArgs.TryGetTarget(out PointerReleasedEventArgs? previous) && ReferenceEquals(previous, e))
            {
                return false;
            }
            LastTouchReleaseArgs.SetTarget(e);
            return true;
        }
    }

    private static bool IsInsideAncestor<T>(Visual? source, Func<T, bool>? predicate = null) where T : Control
    {
        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is T match)
            {
                return predicate is null || predicate(match);
            }
            if (current is NumericUpDown)
            {
                return false;
            }
        }
        return false;
    }
}
