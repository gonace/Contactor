// What makes the app feel like an app on a phone. See docs/ARCHITECTURE.md, User interface.

// No pinch zoom on iPhone and iPad. Every browser there uses Safari's engine, which ignores user-scalable=no in the
// viewport (Android's Chrome follows it), so the two-finger gesture itself is cancelled. One-finger scrolling is
// untouched, and iOS's own zoom (Settings → Accessibility → Zoom) still works.
document.addEventListener("gesturestart", (e) => e.preventDefault());
document.addEventListener("touchmove", (e) => {
    if (e.touches.length > 1) {
        e.preventDefault();
    }
}, { passive: false });

// A short buzz when a button marked data-vibrate is tapped (ON/OFF, All off), so you feel the tap went through.
// Android only: iOS gives web pages no vibration. A disabled button gets no click, so it doesn't buzz either.
document.addEventListener("click", (e) => {
    if (e.target instanceof Element && e.target.closest("[data-vibrate]") && "vibrate" in navigator) {
        navigator.vibrate(15);
    }
});

// The app moves the focus for the person (PageFocus.cs), but never from under their fingers: the call comes from the
// server, so on a slow connection, or with a slow board, the person may already be typing.
const isField = (element) => element instanceof Element && element.matches("input, select, textarea");

// Whether a field was gone into or typed in since a button was last pressed. Not only where the focus is: on an iPhone it
// may stay in a field when a button is tapped, and Enter saves a form from inside one. A tap or a key in the field that
// has the focus already counts too (Enter's own key comes before the click it makes).
let inFieldSincePress = false;

// The fields typed in since then: a new value the person is on their way to.
const typedSincePress = new Set();

// The app empties a field itself: not the person typing.
let emptying = false;
for (const type of ["focusin", "input", "pointerdown", "keydown"]) {
    document.addEventListener(type, (e) => { inFieldSincePress ||= !emptying && isField(e.target); }, true);
}
document.addEventListener("input", (e) => {
    if (!emptying && isField(e.target)) {
        typedSincePress.add(e.target);
    }
}, true);
document.addEventListener("click", (e) => {
    if (e.target instanceof Element && e.target.closest("button")) {
        inFieldSincePress = false;
        typedSincePress.clear();
    }
}, true);

// A new step's heading.
window.contactorFocusHeading = (heading) => {
    if (!isField(document.activeElement)) {
        heading?.focus();
    }
};

// The field to go on in after a button, e.g. the login's first field when the board refused the login.
window.contactorFocusField = (field) => {
    if (!inFieldSincePress || !isField(document.activeElement)) {
        field?.focus();
    }
};

// A password just saved leaves its field, unless the person has typed in it since they pressed the button (issue #724).
// The server can't tell: what they type is still on its way there. Its own copy is emptied by the event.
window.contactorEmptySaved = (field) => {
    if (!field || typedSincePress.has(field)) {
        return;
    }

    emptying = true;
    try {
        field.value = "";
        field.dispatchEvent(new Event("input", { bubbles: true }));
    } finally {
        emptying = false;
    }
};
