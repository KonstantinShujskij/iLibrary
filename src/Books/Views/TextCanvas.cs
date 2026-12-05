using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace Books.Views;

/// <summary>The canvas of a paged reader, with a text cursor over words that can be selected.</summary>
public sealed partial class TextCanvas : Canvas
{
    private bool _textCursor;

    public void SetTextCursor(bool text)
    {
        if (text == _textCursor)
            return;
        _textCursor = text;
        ProtectedCursor = text ? InputSystemCursor.Create(InputSystemCursorShape.IBeam) : null;
    }
}
