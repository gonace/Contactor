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

// The password fields that still hold what a press just saved, or tried to: the next key there begins a new one.
const savedIn = new Set();

// The app empties a field itself: not the person typing.
let emptying = false;
for (const type of ["focusin", "input", "pointerdown", "keydown"]) {
    document.addEventListener(type, (e) => { inFieldSincePress ||= !emptying && isField(e.target); }, true);
}

// The first key after the press takes the whole old password away, so the new one is never added to it, nor short of room
// beside it (a VM201's is 8 characters). The browser does it, as the server's answer may come after the first letters.
const selectSaved = (field) => {
    if (savedIn.has(field)) {
        field.select();
    }
};

// An iPhone has chosen where the letter goes by "beforeinput", so its key selects the old text; the tap does it for a
// paste from the menu. Other keyboards may not name the key: "beforeinput" is for them.
document.addEventListener("keydown", (e) => {
    const letter = e.key?.length === 1 && ((!e.ctrlKey && !e.metaKey) || e.key.toLowerCase() === "v");
    if (letter || e.key === "Backspace" || e.key === "Delete") {
        selectSaved(e.target);
    }
}, true);
document.addEventListener("beforeinput", (e) => {
    if (/^(insert|delete)/.test(e.inputType)) {
        selectSaved(e.target);
        savedIn.delete(e.target);
    }
}, true);
document.addEventListener("input", (e) => {
    if (!emptying && isField(e.target)) {
        typedSincePress.add(e.target);
        savedIn.delete(e.target);
    }
}, true);
document.addEventListener("click", (e) => {
    selectSaved(e.target);
    const button = e.target instanceof Element ? e.target.closest("button") : null;
    if (!button) {
        return;
    }

    inFieldSincePress = false;
    typedSincePress.clear();
    for (const field of document.querySelectorAll("input[data-saved-by-press]")) {
        // In a form only its own submit button saves.
        if (!field.form || (button.form === field.form && button.type === "submit")) {
            savedIn.add(field);
        }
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

// A password just saved leaves its field, unless the person has typed a new one since they pressed the button (issue
// #724). The server can't tell: what they type is still on its way there. Its own copy is emptied by the event. False when
// the field isn't there.
window.contactorEmptySaved = (field) => {
    if (!field) {
        return false;
    }

    savedIn.delete(field);
    if (!typedSincePress.has(field)) {
        emptying = true;
        try {
            field.value = "";
            field.dispatchEvent(new Event("input", { bubbles: true }));
        } finally {
            emptying = false;
        }
    }

    return true;
};
