using Avalonia.Controls;

namespace HandsFree.App.Views;

/// <summary>Modal overlay presenting post-run accuracy, grade breakdown, combo, wrong notes, and top mistake bars.</summary>
public partial class PostRunSummaryView : UserControl
{
    /// <summary>Initializes a new instance of <see cref="PostRunSummaryView"/>.</summary>
    public PostRunSummaryView() => InitializeComponent();
}
