using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Contactor.Web.Components;

/// <summary>
/// Moves the focus for the person, but never from under their fingers: the move comes from the server, so they may have
/// begun to type meanwhile (issues #563 and #722). The browser decides, as only it knows where the focus is (phone.js).
/// When it can't, e.g. because phone.js never loaded, the focus stays where it is: an exception here would end the page's
/// live connection.
/// </summary>
internal static class PageFocus
{
    /// <summary>
    /// When a guide moves to another step: puts the focus on the step's heading, so a screen reader reads where it is,
    /// unless the person is already in one of the step's fields.
    /// </summary>
    public static ValueTask FocusHeadingAsync(this IJSRuntime js, ElementReference heading)
    {
        return Ignored(js.TryInvokeAsync("contactorFocusHeading", heading));
    }

    /// <summary>
    /// After a button: puts the focus on the field to go on in, e.g. the login's first field when the board refused the
    /// login, unless the person went into a field or typed in one since they pressed the button. A password they are
    /// typing would otherwise go on in the user name, where it shows.
    /// </summary>
    public static ValueTask FocusFieldAsync(this IJSRuntime js, ElementReference field)
    {
        return Ignored(js.TryInvokeAsync("contactorFocusField", field));
    }

    /// <summary>
    /// After a password was saved: empties its field, unless the person has typed in it since they pressed the button
    /// (Issue #724). Emptying it from here would take what they type meanwhile. False when the browser couldn't: the
    /// caller empties it.
    /// </summary>
    public static ValueTask<bool> EmptySavedAsync(this IJSRuntime js, ElementReference field)
    {
        return js.TryInvokeAsync("contactorEmptySaved", field);
    }

    private static async ValueTask Ignored(ValueTask<bool> done)
    {
        // Only a nicety: the page works all the same.
        await done;
    }

    private static async ValueTask<bool> TryInvokeAsync(this IJSRuntime js, string function, ElementReference element)
    {
        try
        {
            await js.InvokeVoidAsync(function, element);
            return true;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            return false;
        }
    }
}
