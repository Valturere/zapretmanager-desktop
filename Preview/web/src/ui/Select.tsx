import { ChevronDown } from 'lucide-react';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import type { KeyboardEvent } from 'react';
import { createPortal } from 'react-dom';
import { ScrollArea } from './ScrollArea';

export type Option = { value: string; label: string; disabled?: boolean; reason?: string };

// Adapted from FrameFlow's src/app/ui/Controls.tsx (GPL-3.0).
export function Select({ label, value, options, onChange, disabled, className = '' }: {
  label: string; value: string; options: Option[]; onChange: (value: string) => void; disabled?: boolean; className?: string;
}) {
  const id = useId();
  const trigger = useRef<HTMLButtonElement>(null);
  const popup = useRef<HTMLDivElement>(null);
  const option = useRef<HTMLDivElement>(null);
  const fromKeyboard = useRef(false);
  const [expanded, setExpanded] = useState(false);
  const [present, setPresent] = useState(false);
  const [active, setActive] = useState(-1);
  const [placement, setPlacement] = useState({ left: 0, top: 0, width: 0, height: 0, above: false });
  const [portal, setPortal] = useState<HTMLElement | null>(null);
  const selected = options.findIndex(item => item.value === value);
  const open = expanded && !disabled;

  useEffect(() => {
    setPortal(trigger.current?.closest('dialog') ?? document.getElementById('overlay'));
  }, []);

  useLayoutEffect(() => {
    if (open || !present) return;
    let cancelled = false;
    const frame = requestAnimationFrame(() => {
      const animations = popup.current?.getAnimations() ?? [];
      void Promise.allSettled(animations.map(animation => animation.finished)).then(() => {
        if (!cancelled) setPresent(false);
      });
    });
    return () => { cancelled = true; cancelAnimationFrame(frame); };
  }, [open, present]);

  useEffect(() => { if (disabled) setExpanded(false); }, [disabled]);

  function close(restore = true) {
    setExpanded(false);
    if (restore) trigger.current?.focus({ preventScroll: true });
  }

  function choose(index: number) {
    const item = options[index];
    if (!item || item.disabled || disabled) return;
    onChange(item.value);
    close();
  }

  function move(from: number, step: number) {
    for (let index = from + step; index >= 0 && index < options.length; index += step) {
      if (!options[index].disabled) return index;
    }
    return from;
  }

  function reveal(index = options[selected]?.disabled || selected < 0 ? move(-1, 1) : selected) {
    fromKeyboard.current = true;
    setActive(index);
    setPresent(true);
    setExpanded(true);
  }

  useLayoutEffect(() => {
    if (!open) return;
    function place() {
      const rect = trigger.current!.getBoundingClientRect();
      const margin = 8;
      const gap = 5;
      const parent = trigger.current!.closest('.scroll-viewport');
      const bounds = parent?.getBoundingClientRect();
      if (rect.bottom < (bounds?.top ?? 0) || rect.top > (bounds?.bottom ?? innerHeight)) {
        setExpanded(false);
        return;
      }
      const desired = Math.min(256, options.length * 32 + 10);
      const width = Math.min(innerWidth - margin * 2, Math.max(176, rect.width));
      const below = innerHeight - rect.bottom - gap - margin;
      const above = rect.top - gap - margin;
      const useAbove = below < desired && above > below;
      const height = Math.min(desired, Math.max(0, useAbove ? above : below));
      const next = {
        left: Math.max(margin, Math.min(rect.left, innerWidth - width - margin)),
        top: useAbove ? rect.top - gap - height : rect.bottom + gap,
        width, height, above: useAbove,
      };
      setPlacement(previous => Object.keys(next).every(key => {
        const name = key as keyof typeof next;
        return next[name] === previous[name];
      }) ? previous : next);
    }
    function outside(event: PointerEvent) {
      const node = event.target as Node;
      if (!trigger.current?.contains(node) && !popup.current?.contains(node)) setExpanded(false);
    }
    function reposition(event: Event) {
      if (!(event.target instanceof Node) || !popup.current?.contains(event.target)) place();
    }
    const observer = new ResizeObserver(place);
    observer.observe(trigger.current!);
    place();
    window.addEventListener('resize', place);
    window.addEventListener('scroll', reposition, true);
    document.addEventListener('pointerdown', outside, true);
    return () => {
      observer.disconnect();
      window.removeEventListener('resize', place);
      window.removeEventListener('scroll', reposition, true);
      document.removeEventListener('pointerdown', outside, true);
    };
  }, [open, options.length]);

  useLayoutEffect(() => {
    if (!open || !fromKeyboard.current || !option.current) return;
    const viewport = option.current.closest('.scroll-viewport');
    const row = option.current.getBoundingClientRect();
    const bounds = viewport?.getBoundingClientRect();
    if (!viewport || !bounds) return;
    if (row.top < bounds.top) viewport.scrollTop += row.top - bounds.top;
    if (row.bottom > bounds.bottom) viewport.scrollTop += row.bottom - bounds.bottom;
  }, [open, active, placement.height]);

  function keys(event: KeyboardEvent<HTMLButtonElement>) {
    if (event.key === 'Tab') { close(false); return; }
    if (event.key === 'Escape' && open) {
      event.preventDefault();
      event.stopPropagation();
      close();
      return;
    }
    if (!['ArrowDown', 'ArrowUp', 'Home', 'End', 'Enter', ' '].includes(event.key)) return;
    event.preventDefault();
    fromKeyboard.current = true;
    const current = open ? active : selected;
    if (event.key === 'Home') reveal(move(-1, 1));
    else if (event.key === 'End') reveal(move(options.length, -1));
    else if (event.key === 'ArrowDown') reveal(move(current, 1));
    else if (event.key === 'ArrowUp') reveal(move(current < 0 ? options.length : current, -1));
    else if (open) choose(active);
    else reveal();
  }

  return <>
    <button type="button" ref={trigger} className={'select ' + className} role="combobox" disabled={disabled}
      aria-label={label} aria-haspopup="listbox" aria-expanded={open} aria-controls={open ? id : undefined}
      aria-activedescendant={open && active >= 0 ? id + '-' + active : undefined}
      onKeyDown={keys} onClick={() => open ? close() : reveal()}>
      <span>{options[selected]?.label ?? value}</span><ChevronDown size={14} aria-hidden />
    </button>
    {portal && present && createPortal(<div ref={popup} className="select-popup" role="listbox"
      id={id} aria-label={label} aria-hidden={!open} inert={!open} data-open={open} data-above={placement.above}
      style={{ left: placement.left, top: placement.top, width: placement.width, height: placement.height }}>
      <ScrollArea label={label} tabIndex={-1}>
        {options.map((item, index) => <div key={item.value} id={id + '-' + index}
          ref={index === active ? option : null} role="option" aria-selected={index === selected}
          aria-disabled={item.disabled || undefined} title={item.reason} data-active={index === active}
          onPointerMove={event => {
            if (!item.disabled && (!fromKeyboard.current || event.movementX || event.movementY)) {
              fromKeyboard.current = false;
              setActive(index);
            }
          }}
          onPointerDown={event => { if (event.pointerType === 'mouse') event.preventDefault(); }}
          onClick={() => choose(index)}>
          {index === selected && <span className="option-mark" aria-hidden />}
          <span>{item.label}</span>
        </div>)}
      </ScrollArea>
    </div>, portal)}
  </>;
}
