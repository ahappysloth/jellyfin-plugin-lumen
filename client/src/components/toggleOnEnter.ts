/**
 * A checkbox's onKeyDown: Enter, which a TV remote's OK sends, toggles it as Space does. Browsers leave Enter to submit
 * the form instead; jellyfin-web's own checkboxes toggle on it in every layout too.
 */
export function toggleOnEnter(event: KeyboardEvent): void {
  if (event.key !== 'Enter') return;
  event.preventDefault();
  if (!event.repeat) (event.currentTarget as HTMLInputElement).click();
}
