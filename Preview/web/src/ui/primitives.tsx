import { ArrowDown, ArrowUp, Check, ChevronRight, CircleAlert, LoaderCircle } from 'lucide-react';
import { useId } from 'react';
import type { ButtonHTMLAttributes, InputHTMLAttributes, ReactNode } from 'react';
import type { LucideIcon } from 'lucide-react';
import type { Tone } from '../model';

type ButtonProps = ButtonHTMLAttributes<HTMLButtonElement> & {
  icon?: LucideIcon; kind?: 'primary' | 'secondary' | 'quiet' | 'danger'; busy?: boolean;
};

export function Button({ icon: Icon, kind = 'secondary', className = '', busy, children, disabled, ...props }: ButtonProps) {
  return <button type="button" className={`button ${kind} ${className}`} disabled={disabled || busy}
    aria-busy={busy || undefined} {...props}>
    {busy ? <LoaderCircle size={15} aria-hidden /> : Icon && <Icon size={15} aria-hidden />}
    {children}
  </button>;
}

export function IconButton({ label, ...props }: ButtonProps & { label: string }) {
  return <span className="icon-tooltip"><Button {...props} className={'icon-button ' + (props.className ?? '')}
    aria-label={label} /><span className="tooltip" aria-hidden>{label}</span></span>;
}

export function Status({ tone = 'muted', children }: { tone?: Tone; children: ReactNode }) {
  return <span className="status" data-tone={tone}><i aria-hidden />{children}</span>;
}

export function Switch({ label, checked, onChange, disabled }: {
  label: string; checked: boolean; onChange: (value: boolean) => void; disabled?: boolean;
}) {
  return <button type="button" className="switch" role="switch" aria-label={label} aria-checked={checked}
    disabled={disabled} onClick={() => onChange(!checked)}><i /></button>;
}

export function Checkbox({ label, checked, onChange, disabled }: {
  label: string; checked: boolean | 'mixed'; onChange: (event: React.MouseEvent<HTMLButtonElement>) => void; disabled?: boolean;
}) {
  return <button type="button" className="checkbox" role="checkbox" aria-label={label} aria-checked={checked}
    disabled={disabled} onClick={onChange}>
    {checked === 'mixed' ? <i /> : checked && <Check size={12} aria-hidden />}
  </button>;
}

export function Input({ label, error, className = '', ...props }: InputHTMLAttributes<HTMLInputElement> & {
  label: string; error?: string | false;
}) {
  const id = useId();
  return <div className={'input-wrap ' + className}>
    <input {...props} className="input" aria-label={label} aria-invalid={!!error}
      aria-describedby={error ? id : undefined} />
    {error && <span className="field-error" id={id}>{error}</span>}
  </div>;
}

export function Setting({ label, hint, children }: { label: string; hint?: ReactNode; children: ReactNode }) {
  return <div className="setting">
    <div className="setting-text"><span>{label}</span>{hint && <small>{hint}</small>}</div>
    <div className="setting-control">{children}</div>
  </div>;
}

export function Section({ title, hint, children, collapsible = false, open = false, id }: {
  title: string; hint?: string; children: ReactNode; collapsible?: boolean; open?: boolean; id?: string;
}) {
  const titleBlock = <div><h2>{title}</h2>{hint && <p>{hint}</p>}</div>;
  if (collapsible) return <details className="settings-section" open={open || undefined} id={id}>
    <summary><ChevronRight size={15} aria-hidden />{titleBlock}</summary>
    <div className="section-fields">{children}</div>
  </details>;
  return <section className="settings-section section-grid" id={id}>
    <header>{titleBlock}</header>
    <div className="section-fields">{children}</div>
  </section>;
}

export function PageHeader({ title, description, children }: { title: string; description: string; children?: ReactNode }) {
  return <header className="page-heading">
    <div><h1 tabIndex={-1}>{title}</h1><p>{description}</p></div>
    {children && <div className="actions">{children}</div>}
  </header>;
}

export function Segmented({ label, items, value, onChange }: {
  label: string; items: { value: string; label: string }[]; value: string; onChange: (value: string) => void;
}) {
  return <div className="segmented" role="group" aria-label={label}>
    {items.map(item => <button key={item.value} type="button" aria-pressed={item.value === value}
      onClick={() => onChange(item.value)}>{item.label}</button>)}
  </div>;
}

export function Progress({ done, total, label }: { done: number; total: number; label: string }) {
  return <div className="progress" role="progressbar" aria-label={label} aria-valuenow={done} aria-valuemax={total}>
    <div style={{ width: `${total ? done / total * 100 : 0}%` }} />
  </div>;
}

export function Callout({ children, tone = 'warn' }: { children: ReactNode; tone?: Tone }) {
  return <div className="callout" data-tone={tone}><CircleAlert size={16} aria-hidden /><div>{children}</div></div>;
}

export function SortHeader({ children, order, onClick, className }: {
  children: ReactNode; order?: 'ascending' | 'descending'; onClick: () => void; className?: string;
}) {
  return <th scope="col" aria-sort={order} className={className}><button type="button" onClick={onClick}>
    {children}{order === 'ascending' ? <ArrowUp size={12} aria-hidden /> : order === 'descending' && <ArrowDown size={12} aria-hidden />}
  </button></th>;
}
