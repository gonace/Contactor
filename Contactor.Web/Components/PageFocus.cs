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
        return FocusAsync(js, "contactorFocusHeading", heading);
    }

    /// <summary>
    /// After a button: puts the focus on the field to go on in, e.g. the login's first field when the board refused the
    /// login, unless the person went into a field or typed in one since they pressed the button. A password they are
    /// typing would otherwise go on in the user name, where it shows.
    /// </summary>
    public static ValueTask FocusFieldAsync(this IJSRuntime js, ElementReference field)
    {
        return FocusAsync(js, "contactorFocusField", field);
    }

    /// <summary>
    /// After a password was saved: empties its field, marked <c>data-saved-by-press</c>, unless the person has typed a new
    /// one since they pressed the button (Issue #724). Emptying the field from here would take that too. False when the browser couldn't
    /// or the field isn't there: the caller empties its own copy.
    /// </summary>
    public static async ValueTask<bool> EmptySavedAsync(this IJSRuntime js, ElementReference field)
    {
        try
        {
            return await js.InvokeAsync<bool>("contactorEmptySaved", field);
        }
        catch (Exception ex) when (IsBrowserGone(ex))
        {
            return false;
        }
    }

    private static async ValueTask FocusAsync(IJSRuntime js, string function, ElementReference element)
    {
        try
        {
            await js.InvokeVoidAsync(function, element);
        }
        catch (Exception ex) when (IsBrowserGone(ex))
        {
            // Only a nicety: the page works all the same.
        }
    }

    // No such function, no connection, or no answer in time (a phone asleep).
    private static bool IsBrowserGone(Exception ex)
    {
        return ex is JSException or JSDisconnectedException or TaskCanceledException;
    }
}
