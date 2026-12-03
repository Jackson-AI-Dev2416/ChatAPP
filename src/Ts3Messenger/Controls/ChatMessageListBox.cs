using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ts3Messenger.Models;

namespace Ts3Messenger.Controls;

/// <summary>
/// Virtualized chat list. Rows are built only when a container is realized.
/// </summary>
public sealed class ChatMessageListBox : ListBox
{
    public Action<ListBoxItem, ChatMessage>? BindRow { get; set; }
    public Action<ChatMessage>? UnbindRow { get; set; }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is ListBoxItem row && item is ChatMessage message)
        {
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            row.Padding = new Thickness(0);
            row.Margin = new Thickness(0);
            row.Focusable = false;
            row.Background = Brushes.Transparent;
            row.BorderThickness = new Thickness(0);
            BindRow?.Invoke(row, message);
        }
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (item is ChatMessage message)
            UnbindRow?.Invoke(message);
        if (element is ListBoxItem row)
            row.Content = null;
        base.ClearContainerForItemOverride(element, item);
    }
}
