import { Check } from 'lucide-react';
import { useLayoutEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { Button } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';

export function FormActions({ label, dirty, invalid, save, reset }: {
  label: string; dirty: boolean; invalid?: boolean; save: () => void; reset: () => void;
}) {
  const [host, setHost] = useState<HTMLElement | null>(null);
  useLayoutEffect(() => { setHost(document.getElementById('form-footer')); }, []);
  if (!host) return null;

  return createPortal(<div className="form-actions" data-dirty={dirty} inert={!dirty}>
    <div className="form-actions-inner">
      <div className="form-actions-content">
        <span role="status" data-tone={invalid ? 'error' : undefined}>
          {dirty && (invalid ? 'Проверьте выделенные поля' : 'Есть несохранённые изменения')}
        </span>
        <div className="actions">
          <Button disabled={!dirty} onClick={reset}>Отмена</Button>
          <Button kind="primary" icon={Check} aria-label={label} disabled={!dirty || invalid} onClick={save}>Сохранить</Button>
        </div>
      </div>
    </div>
  </div>, host);
}

export function integerError(value: string, min: number, max: number): string | false {
  return !/^\d+$/.test(value) || Number(value) < min || Number(value) > max ? `Введите число от ${min} до ${max}.` : false;
}

export function TextLines({ label, value, onChange, onBlur, disabled, placeholder, className = '' }: {
  label: string; value: string; onChange: (value: string) => void; onBlur?: () => void; disabled?: boolean; placeholder?: string; className?: string;
}) {
  return <ScrollArea label={label} tabIndex={-1} className={'inline-editor ' + className}>
    <div className="textarea-mirror">
      <pre aria-hidden>{value + '\n'}</pre>
      <textarea aria-label={label} spellCheck={false} value={value}
        disabled={disabled} placeholder={placeholder}
        onChange={event => onChange(event.target.value)}
        onBlur={onBlur} />
    </div>
  </ScrollArea>;
}
