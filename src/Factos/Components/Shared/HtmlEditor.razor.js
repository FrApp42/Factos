export function read(field) {
    return new TextEncoder().encode(field.contentDocument ? visible(field.contentDocument.body) : field.value.trim());
}

function visible(body) {
    return body.textContent.trim() || body.querySelector('img') ? body.innerHTML.trim() : '';
}

// execCommand is deprecated but has no replacement, and every browser still ships it.
export function format(frame, command) {
    frame.contentDocument.body.focus();
    frame.contentDocument.execCommand(command);
}
