using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinUIAppKit.Localization;

/// <summary>
/// Keeps the text a closed <see cref="ComboBox"/> shows in step with its chosen item. WinUI copies a
/// text item's content into the box when the item is chosen or the list closes, and never looks at the
/// item again, so an item relabelled later would leave the old text showing.
/// </summary>
internal static class ComboBoxFace
{
    /// <summary>The name of the part of WinUI's ComboBox template that shows the chosen item.</summary>
    private const string PresenterPart = "ContentPresenter";

    /// <summary>
    /// Shows <paramref name="text"/> in the box if <paramref name="item"/> is its combo box's chosen item.
    /// Writes to the box instead of choosing the item again, which would raise SelectionChanged and make
    /// apps save a choice nobody made. Does nothing for an item outside a combo box, or for a box that
    /// isn't showing a copied text: one not drawn yet or with its list open takes the item's new text by
    /// itself.
    /// </summary>
    public static void Refresh(ComboBoxItem item, string text)
    {
        if (ItemsControl.ItemsControlFromItemContainer(item) is not ComboBox combo || !Equals(combo.SelectedItem, item))
        {
            return;
        }

        if (FindPresenter(combo) is { Content: string } presenter)
        {
            presenter.Content = text;
        }
    }

    /// <summary>
    /// The part showing the chosen item, or null before the template is applied. Searches level by level:
    /// a control in the header, such as a button, can have a part of the same name, but deeper down.
    /// </summary>
    private static ContentPresenter? FindPresenter(ComboBox combo)
    {
        var pending = new Queue<DependencyObject>([combo]);
        while (pending.TryDequeue(out var parent))
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ContentPresenter { Name: PresenterPart } presenter)
                {
                    return presenter;
                }

                pending.Enqueue(child);
            }
        }

        return null;
    }
}
