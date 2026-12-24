using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Contactor.Web.Components;

/// <summary>Where the focus goes when a guide moves to another step.</summary>
internal static class HeadingFocus
{
    /// <summary>
    /// Puts the focus on the step's heading, so a screen reader reads where it is, unless the person is already in one of
    /// the step's fields: on a slow connection this comes after they began to type, and would take the focus from under
    /// their fingers (issue #563). The browser decides, as only it knows where the focus is.
    /// </summary>
    public static ValueTask FocusHeadingAsync(this IJSRuntime js, ElementReference heading)
    {
        return js.InvokeVoidAsync("contactorFocusHeading", heading);
    }
}
