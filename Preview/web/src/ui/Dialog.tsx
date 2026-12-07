import { X } from 'lucide-react';
import { useId, useLayoutEffect, useRef } from 'react';
import type { ReactNode } from 'react';
import { IconButton } from './primitives';

export interface DialogSpec {
  title: string;
  description?: string;
  wide?: boolean | 'report';
  dismiss?: () => boolean;
  body?: (close: () => void) => ReactNode;
}

export function Dialog({ spec, onClose }: { spec: DialogSpec; onClose: () => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const title = useId();
  const description = useId();
  function dismiss() {
    if (spec.dismiss?.() !== false) onClose();
  }

  useLayoutEffect(() => {
    const dialog = ref.current!;
    const previous = document.activeElement;
    dialog.showModal();
    return () => {
      dialog.close();
      if (previous instanceof HTMLElement && previous.isConnected) previous.focus({ preventScroll: true });
    };
  }, []);

  return <dialog ref={ref} className={`dialog${spec.wide ? ' wide' : ''}${spec.wide === 'report' ? ' report-dialog' : ''}`} aria-labelledby={title}
    aria-describedby={spec.description ? description : undefined}
    onCancel={event => { event.preventDefault(); dismiss(); }}>
    <header className="dialog-heading">
      <div><h2 id={title}>{spec.title}</h2>{spec.description && <p id={description}>{spec.description}</p>}</div>
      <IconButton label="Закрыть диалог" icon={X} kind="quiet" autoFocus onClick={dismiss} />
    </header>
    {spec.body?.(onClose)}
  </dialog>;
}
