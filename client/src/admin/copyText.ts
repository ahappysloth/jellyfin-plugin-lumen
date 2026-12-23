/** Copies text: the Clipboard API where the page is secure, else a selected textarea and the copy command. */
export async function copyText(text: string, doc: Document = document): Promise<boolean> {
  try {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // Refused (no permission): try the old way.
  }
  const focused = doc.activeElement as HTMLElement | null;
  const area = doc.createElement('textarea');
  area.value = text;
  area.setAttribute('readonly', '');
  area.style.position = 'fixed';
  area.style.opacity = '0';
  doc.body.appendChild(area);
  area.select();
  let done: boolean;
  try {
    done = doc.execCommand('copy');
  } catch {
    done = false;
  }
  area.remove();
  // Selecting it takes the focus in some browsers, and a TV's D-pad would lose its place.
  focused?.focus({ preventScroll: true });
  return done;
}
