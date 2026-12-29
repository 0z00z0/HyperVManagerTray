using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>The figures of an export: the total, the time it has taken, and one line with a bar for each disk.</summary>
internal sealed class ExportProgressView
{
    private readonly TextBlock  _total     = SettingsStyle.Small("");
    private readonly TextBlock  _estimated = SettingsStyle.Small(ExportProgressRules.EstimatedText);
    private readonly StackPanel _rows      = new() { Spacing = 8 };
    private readonly List<(TextBlock Size, TextBlock State, ProgressBar Bar)> _parts = [];
    private string[] _labels = [];

    public StackPanel Root { get; } = new() { Spacing = 8 };

    public ExportProgressView()
    {
        Root.Children.Add(_total);
        Root.Children.Add(_rows);
        Root.Children.Add(_estimated);
    }

    public void Show(ExportProgress? progress, TimeSpan elapsed)
    {
        Root.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (progress is null) return;

        _total.Text = $"Total: {progress.Text}\nElapsed: {ExportProgressRules.ElapsedText(elapsed)}";
        _estimated.Visibility = progress.Estimated ? Visibility.Visible : Visibility.Collapsed;
        _rows.Visibility      = progress.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        string[] labels = [.. progress.Rows.Select(r => r.Label)];
        if (!labels.SequenceEqual(_labels)) Build(labels);
        for (int i = 0; i < _parts.Count; i++)
        {
            var (row, part) = (progress.Rows[i], _parts[i]);
            part.Size.Text  = row.SizeText;
            part.State.Text = row.StateText;
            part.Bar.Value  = row.Percent;
        }
    }

    private void Build(string[] labels)
    {
        _labels = labels;
        _parts.Clear();
        _rows.Children.Clear();
        foreach (var label in labels)
        {
            var name = SettingsStyle.Small(label);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(name, label);
            var size  = SettingsStyle.Small("");
            var state = SettingsStyle.Small("");
            state.MinWidth      = 36;
            state.TextAlignment = TextAlignment.Right;
            var bar = new ProgressBar { Maximum = 100 };
            AutomationProperties.SetName(bar, label);

            var row = new Grid { ColumnSpacing = 10, RowSpacing = 2 };
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            foreach (var (part, width) in new[]
                { (name, new GridLength(1, GridUnitType.Star)), (size, GridLength.Auto), (state, GridLength.Auto) })
            {
                Grid.SetColumn(part, row.ColumnDefinitions.Count);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
                row.Children.Add(part);
            }
            Grid.SetRow(bar, 1);
            Grid.SetColumnSpan(bar, 3);
            row.Children.Add(bar);
            _rows.Children.Add(row);
            _parts.Add((size, state, bar));
        }
    }
}
