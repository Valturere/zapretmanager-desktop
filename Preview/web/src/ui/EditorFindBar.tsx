import { ArrowDown, ArrowUp, X } from 'lucide-react';
import { useEffect, useRef } from 'react';
import type { KeyboardEvent } from 'react';
import { formatFindCounter } from '../search-core';

export interface EditorFindBarProps {
  open: boolean;
  query: string;
  activeIndex: number;
  totalMatches: number;
  capped?: boolean;
  onQueryChange: (value: string) => void;
  onPrev: () => void;
  onNext: () => void;
  onClose: () => void;
  focusTrigger: number;
}

export function EditorFindBar({
  open,
  query,
  activeIndex,
  totalMatches,
  capped = false,
  onQueryChange,
  onPrev,
  onNext,
  onClose,
  focusTrigger,
}: EditorFindBarProps) {
  const inputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (!open) return;
    const input = inputRef.current;
    if (!input) return;
    input.focus({ preventScroll: true });
    input.select();
  }, [open, focusTrigger]);

  if (!open) return null;

  const hasQuery = query.length > 0;
  const counterText = !hasQuery ? '' : formatFindCounter(activeIndex, totalMatches, capped);
  const noMatches = hasQuery && totalMatches === 0;
  const limitHint = capped
    ? `Показаны первые ${totalMatches.toLocaleString('ru-RU')} совпадений — уточните запрос для полного поиска`
    : undefined;

  function onKeyDown(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === 'Enter') {
      event.preventDefault();
      event.stopPropagation();
      if (event.shiftKey) onPrev();
      else onNext();
      return;
    }
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onClose();
    }
  }

  return <div className="editor-find-bar" role="search" aria-label="Поиск по списку">
    <input
      ref={inputRef}
      type="text"
      className="editor-find-input"
      value={query}
      placeholder="Найти в списке"
      aria-label="Найти в списке"
      spellCheck={false}
      onChange={event => onQueryChange(event.target.value)}
      onKeyDown={onKeyDown}
    />
    {hasQuery && <span
      className="editor-find-count"
      data-empty={noMatches || undefined}
      data-capped={capped || undefined}
      title={limitHint}
      aria-label={limitHint ? `${counterText}. ${limitHint}` : counterText}
      aria-live="polite"
    >
      {counterText}
    </span>}
    <span className="editor-find-divider" aria-hidden />
    <button type="button" className="editor-find-btn" aria-label="Предыдущее совпадение (Shift+Enter)"
      title="Предыдущее совпадение (Shift+Enter)" disabled={totalMatches === 0} onClick={onPrev}>
      <ArrowUp size={14} aria-hidden />
    </button>
    <button type="button" className="editor-find-btn" aria-label="Следующее совпадение (Enter)"
      title="Следующее совпадение (Enter)" disabled={totalMatches === 0} onClick={onNext}>
      <ArrowDown size={14} aria-hidden />
    </button>
    <button type="button" className="editor-find-btn" aria-label="Закрыть поиск (Esc)"
      title="Закрыть поиск (Esc)" onClick={onClose}>
      <X size={14} aria-hidden />
    </button>
  </div>;
}
