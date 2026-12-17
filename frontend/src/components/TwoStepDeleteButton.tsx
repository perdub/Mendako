import { useEffect, useState } from 'react';
import { Trash2 } from 'lucide-react';

interface TwoStepDeleteButtonProps {
  onConfirm: () => void | Promise<void>;
  label?: string;
  confirmLabel?: string;
  iconOnly?: boolean;
  ariaLabel?: string;
  disabled?: boolean;
}

/** Inline two-step delete button (first click arms for 3s, second click commits). */
export function TwoStepDeleteButton({
  onConfirm,
  label = 'Delete',
  confirmLabel = 'Confirm?',
  iconOnly = false,
  ariaLabel = 'Delete item',
  disabled = false,
}: TwoStepDeleteButtonProps) {
  const [armed, setArmed] = useState(false);

  useEffect(() => {
    if (!armed) return;
    const timer = window.setTimeout(() => setArmed(false), 3000);
    return () => window.clearTimeout(timer);
  }, [armed]);

  const handleClick = () => {
    if (!armed) {
      setArmed(true);
      return;
    }
    setArmed(false);
    void onConfirm();
  };

  if (armed) {
    return (
      <button
        type="button"
        onClick={handleClick}
        disabled={disabled}
        aria-label={confirmLabel}
        className="rounded border border-red-500/80 bg-red-600 px-2 py-1 text-[11px] font-semibold text-white transition hover:bg-red-500 disabled:opacity-40"
      >
        {confirmLabel}
      </button>
    );
  }

  if (iconOnly) {
    return (
      <button
        type="button"
        onClick={handleClick}
        disabled={disabled}
        title={label}
        aria-label={ariaLabel}
        className="btn-icon hover:text-red-300"
      >
        <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
      </button>
    );
  }

  return (
    <button
      type="button"
      onClick={handleClick}
      disabled={disabled}
      className="btn-danger"
    >
      <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
      {label}
    </button>
  );
}
