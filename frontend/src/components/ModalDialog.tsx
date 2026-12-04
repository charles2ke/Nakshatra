import { useCallback, useLayoutEffect, useRef } from 'react';
import type { ReactNode } from 'react';

interface Props {
  open: boolean;
  /** Called after the dialog closes itself: Escape, a click on the backdrop, or the browser. */
  onClose: () => void;
  labelledBy: string;
  className: string;
  testId: string;
  children: ReactNode;
  returnFocus?: HTMLElement;
}

/**
 * A native modal `<dialog>`. The page behind it is inert while it is open, Escape or a click on the backdrop
 * closes it, and focus goes back to the element that had it before it opened, if that is still on the page.
 */
export default function ModalDialog({ open, onClose, labelledBy, className, testId, children, returnFocus }: Props) {
  const dialog = useRef<HTMLDialogElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  const pressedBackdrop = useRef(false);

  const restoreFocus = useCallback(() => {
    const target = opener.current;
    opener.current = null;
    const active = document.activeElement;
    const focusLost = !active || active === document.body || !!dialog.current?.contains(active);
    if (target?.isConnected && focusLost) target.focus();
  }, []);

  useLayoutEffect(() => {
    const el = dialog.current;
    if (!el) return;
    if (open && !el.open) {
      const active = document.activeElement;
      opener.current = returnFocus ?? (active instanceof HTMLElement && active !== document.body ? active : null);
      el.showModal();
    } else if (!open && el.open) {
      el.close();
      restoreFocus();
    }
  }, [open, restoreFocus, returnFocus]);

  // Hand focus back even when the owner unmounts the dialog while it is open.
  useLayoutEffect(() => {
    const el = dialog.current;
    return () => {
      if (el?.open) {
        el.close();
        restoreFocus();
      }
    };
  }, [restoreFocus]);

  return (
    <dialog
      ref={dialog}
      className={className}
      data-testid={testId}
      aria-labelledby={labelledBy}
      onClose={e => {
        // The close event is queued, so it can arrive after the dialog has been opened again.
        if (e.currentTarget.open) return;
        restoreFocus();
        onClose();
      }}
      onPointerDown={e => { pressedBackdrop.current = e.target === e.currentTarget; }}
      onClick={e => {
        // Only a press and release both on the backdrop closes it, so a drag out of the panel does not.
        if (pressedBackdrop.current && e.target === e.currentTarget) e.currentTarget.close();
        pressedBackdrop.current = false;
      }}
    >
      {open && <div className="dialog-body">{children}</div>}
    </dialog>
  );
}
