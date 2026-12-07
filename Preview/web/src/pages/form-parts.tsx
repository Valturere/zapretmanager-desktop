import { Check } from 'lucide-react';
import { Button } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';

export function FormActions({ label, dirty, invalid, save, reset }: {
  label: string; dirty: boolean; invalid?: boolean; save: () => void; reset: () => void;
}) {
  return <div className="form-actions">
    <span role="status">{invalid ? 'Проверьте выделенные поля' : dirty ? 'Есть несохранённые изменения' : 'Изменения сохранены'}</span>
    <div className="actions">
      <Button disabled={!dirty} onClick={reset}>Отмена</Button>
      <Button kind="primary" icon={Check} aria-label={label} disabled={!dirty || invalid} onClick={save}>Сохранить</Button>
    </div>
  </div>;
}

export function integerError(value: string, min: number, max: number) {
  return !/^\d+$/.test(value) || Number(value) < min || Number(value) > max ? `Введите число от ${min} до ${max}.` : false;
}

export function TextLines({ label, value, onChange, disabled, placeholder, className = '' }: {
  label: string; value: string; onChange: (value: string) => void; disabled?: boolean; placeholder?: string; className?: string;
}) {
  return <ScrollArea label={label} tabIndex={-1} className={'inline-editor ' + className}>
    <div className="textarea-mirror">
      <pre aria-hidden>{value + '\n'}</pre>
      <textarea aria-label={label} spellCheck={false} value={value}
        disabled={disabled} placeholder={placeholder} onChange={event => onChange(event.target.value)} />
    </div>
  </ScrollArea>;
}
