using System.Windows.Controls;
using System.Windows.Input;

namespace VRThumbnailMaker.App.Controls;

public sealed class CommitOnEnterTextBox : TextBox
{
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            GetBindingExpression(TextProperty)?.UpdateSource();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
