using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Foldwell;

public partial class MainWindow
{
    private readonly Dictionary<Document, TabFace> documentTabFaces = new();
    private TabFace? visibleTabFace;

    private void RebuildTabs()
    {
        foreach (var entry in documentTabFaces.Keys.Where(entry => !tabs.Contains(entry)).ToArray())
        {
            DocumentTabs.Children.Remove(documentTabFaces[entry].Container);
            documentTabFaces.Remove(entry);
        }
        foreach (var entry in tabs)
        {
            var title = entry.Audio ? workspace.Recordings.GetValueOrDefault(entry.Id)?.Title :
                workspace.Notes.GetValueOrDefault(entry.Id)?.Info.Title;
            if (title is null) continue;
            if (!documentTabFaces.TryGetValue(entry, out var tab))
            {
                tab = new TabFace(title, () => OpenDocument(entry), () => CloseTab(entry),
                    entry.Audio ? (Geometry)FindResource("RecordingsGlyph") : null);
                documentTabFaces.Add(entry, tab);
                DocumentTabs.Children.Add(tab.Container);
            }
            tab.UpdateTitle(title);
        }
        WorkspaceTabs.Visibility = VisibleWhen(document is not null && documentTabFaces.Count != 0);
        var current = document is { } entryToShow ? documentTabFaces.GetValueOrDefault(entryToShow) : null;
        if (current == visibleTabFace) return;
        visibleTabFace?.Select(false);
        visibleTabFace = current;
        if (current is null) return;
        current.Select(true);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (visibleTabFace == current) current.Container.BringIntoView();
        }));
    }

    private sealed class TabFace
    {
        private readonly TextBlock label = new() { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 144 };
        private readonly Button openButton;
        private readonly Button closeButton;
        internal Border Container { get; } = new();

        internal TabFace(string title, Action open, Action close, Geometry? icon)
        {
            Container.SetResourceReference(StyleProperty, "TabSurface");
            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Container.Child = controls;
            var tabLabel = new DockPanel();
            if (icon is not null)
            {
                var mark = new Path
                {
                    Data = icon, Width = 12, Height = 12, Stretch = Stretch.Uniform, StrokeThickness = 1.35,
                    StrokeLineJoin = PenLineJoin.Round, Margin = new Thickness(0, 0, 6, 0)
                };
                mark.SetResourceReference(Shape.StrokeProperty, "Muted");
                DockPanel.SetDock(mark, Dock.Left);
                tabLabel.Children.Add(mark);
            }
            tabLabel.Children.Add(label);
            openButton = new Button { Content = tabLabel };
            openButton.SetResourceReference(StyleProperty, "TabOpen");
            openButton.Click += (_, _) => open();
            controls.Children.Add(openButton);
            var glyph = new Path
            {
                Data = Geometry.Parse("M1,1 L8,8 M8,1 L1,8"), Width = 8, Height = 8, Stretch = Stretch.Uniform,
                StrokeThickness = 1.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            glyph.SetResourceReference(Shape.StrokeProperty, "Muted");
            closeButton = new Button { Content = glyph };
            closeButton.SetResourceReference(StyleProperty, "TabClose");
            closeButton.Click += (_, _) => close();
            controls.Children.Add(closeButton);
            AttachContextMenu(Container, () => [(AutomationProperties.GetName(closeButton), close)]);
            Container.PreviewMouseUp += (_, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                close();
            };
            UpdateTitle(title);
        }

        internal void UpdateTitle(string title)
        {
            if (label.Text == title) return;
            label.Text = title;
            openButton.ToolTip = title;
            AutomationProperties.SetName(openButton, $"Open {title}");
            var closeLabel = $"Close {title}";
            closeButton.ToolTip = closeLabel;
            AutomationProperties.SetName(closeButton, closeLabel);
        }

        internal void Select(bool selected)
        {
            Container.Tag = selected ? "Selected" : null;
            Mark(openButton, selected);
        }
    }
}
