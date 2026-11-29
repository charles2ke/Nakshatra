import { useEffect, useLayoutEffect, useRef } from 'react';

interface ConfirmPanelProps {
  /** Test id of the button that opens the panel; the panel's own ids are `{id}-panel`, `{id}-confirm` and `{id}-keep`. */
  id: string;
  message: string;
  confirmLabel: string;
  keepLabel: string;
  busy: boolean;
  onConfirm: () => void;
  onKeep: () => void;
}

/**
 * Inline "are you sure?" step before a destructive action. The opening button should set
 * `aria-expanded` and `aria-controls={`${id}-panel`}`. Escape or the keep button closes it, and
 * focus goes back to the opening button if that is still on the page.
 */
export default function ConfirmPanel({ id, message, confirmLabel, keepLabel, busy, onConfirm, onKeep }: ConfirmPanelProps) {
  const panel = useRef<HTMLDivElement>(null);
  const keep = useRef<HTMLButtonElement>(null);
  const opener = useRef<HTMLElement | null>(null);

  useLayoutEffect(() => {
    const active = document.activeElement;
    if (active instanceof HTMLElement && !panel.current?.contains(active)) opener.current = active;
    // Start on the safe choice so an accidental Enter deletes nothing.
    keep.current?.focus();
  }, []);

  // Runs after the panel has left the page, once the opener has been re-enabled.
  useEffect(() => () => {
    const target = opener.current;
    if (target?.isConnected && (!document.activeElement || document.activeElement === document.body)) target.focus();
  }, []);

  return (
    <div
      ref={panel}
      id={`${id}-panel`}
      className="confirm-panel"
      role="group"
      aria-labelledby={`${id}-text`}
      data-testid={`${id}-panel`}
      onKeyDown={e => { if (e.key === 'Escape' && !busy) onKeep(); }}
    >
      <p id={`${id}-text`}>{message}</p>
      <div className="confirm-actions">
        <button type="button" className="btn-danger" data-testid={`${id}-confirm`} disabled={busy} onClick={onConfirm}>{confirmLabel}</button>
        <button ref={keep} type="button" className="btn-secondary" data-testid={`${id}-keep`} disabled={busy} onClick={onKeep}>{keepLabel}</button>
      </div>
    </div>
  );
}
