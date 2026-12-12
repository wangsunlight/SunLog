type CloseHandler = () => void;

const stack: CloseHandler[] = [];
let listening = false;

function onKeyDown(e: KeyboardEvent) {
  if (e.key !== 'Escape' || stack.length === 0) return;
  // Let open Reka Select / Popover / DropdownMenu handle Escape first
  if (document.querySelector('[data-reka-popper-content-wrapper]')) return;
  const top = stack[stack.length - 1];
  if (top) {
    e.stopPropagation();
    top();
  }
}

export function pushModalEscape(handler: CloseHandler): () => void {
  stack.push(handler);
  if (!listening && typeof window !== 'undefined') {
    window.addEventListener('keydown', onKeyDown);
    listening = true;
  }
  return () => {
    const idx = stack.lastIndexOf(handler);
    if (idx >= 0) stack.splice(idx, 1);
    if (stack.length === 0 && listening && typeof window !== 'undefined') {
      window.removeEventListener('keydown', onKeyDown);
      listening = false;
    }
  };
}
