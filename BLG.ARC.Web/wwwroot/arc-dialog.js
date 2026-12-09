export function openDialog(dialog) {
  if (!dialog || dialog.open) return;
  dialog.addEventListener('cancel', event => {
    event.preventDefault();
    dialog.querySelector('[data-arc-dialog-close]')?.click();
  });
  dialog.showModal();
}
