using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Contactor.Web.Components;

/// <summary>Where the focus goes when a guide moves to another step.</summary>
internal static class HeadingFocus
{
    /// <summary>
    /// Puts the focus on the step's heading, so a screen reader reads where it is, unless the person is already in one of
    /// the step's fields: on a slow connection this comes after they began to type, and would take the focus from under
    /// their fingers (issue #563). The browser decides, as only it knows where the focus is (phone.js). When it can't, e.g.
    /// because phone.js never loaded, the focus stays where it is: an exception here would end the page's live connection.
    /// </summary>
    public static async ValueTask FocusHeadingAsync(this IJSRuntime js, ElementReference heading)
    {
        try
        {
            await js.InvokeVoidAsync("contactorFocusHeading", heading);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            // Only a nicety: the step shows all the same.
        }
    }
}
