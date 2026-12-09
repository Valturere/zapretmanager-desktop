import { useCallback, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { PointerEvent, ReactNode, Ref } from 'react';
import { EditorFindBar } from './EditorFindBar';

const LINE_HEIGHT = 20;
const PAD_TOP = 10;
const PAD_LEFT = 12;
const FIND_SAFE_TOP_PX = 56;
const LARGE_TEXT_THRESHOLD = 100_000;

export interface SearchMatch {
  start: number;
  end: number;
  line: number;
  col: number;
}

export interface VirtualListEditorHandle {
  openOrToggleFind: () => void;
  closeFind: () => boolean;
  isFindOpen: () => boolean;
  focusEditor: () => void;
}

interface LineIndex {
  starts: number[];
  ends: number[];
}

function buildLineIndex(text: string): LineIndex {
  const starts: number[] = [0];
  const ends: number[] = [];
  for (let i = 0; i < text.length; i++) {
    if (text.charCodeAt(i) === 10) {
      ends.push(i > 0 && text.charCodeAt(i - 1) === 13 ? i - 1 : i);
      starts.push(i + 1);
    }
  }
  ends.push(text.length);
  return { starts, ends };
}

function findLineForOffset(starts: number[], offset: number): number {
  let low = 0;
  let high = starts.length - 1;
  while (low <= high) {
    const mid = (low + high) >>> 1;
    if (starts[mid] <= offset) {
      if (mid + 1 >= starts.length || starts[mid + 1] > offset) return mid;
      low = mid + 1;
    } else {
      high = mid - 1;
    }
  }
  return 0;
}

function computeMatches(text: string, lowerText: string, query: string, lineIndex: LineIndex): SearchMatch[] {
  if (!query) return [];
  const needle = query.toLocaleLowerCase();
  if (!needle) return [];
  const matches: SearchMatch[] = [];
  let pos = 0;
  const maxMatches = 100_000;
  while (pos <= lowerText.length - needle.length && matches.length < maxMatches) {
    const found = lowerText.indexOf(needle, pos);
    if (found < 0) break;
    const line = findLineForOffset(lineIndex.starts, found);
    matches.push({
      start: found,
      end: found + needle.length,
      line,
      col: found - lineIndex.starts[line],
    });
    pos = found + Math.max(1, needle.length);
  }
  return matches;
}

export function VirtualListEditor({
  label,
  value,
  onChange,
  disabled,
  placeholder,
  editorRef,
}: {
  label: string;
  value: string;
  onChange: (next: string) => void;
  disabled?: boolean;
  placeholder?: string;
  editorRef?: Ref<VirtualListEditorHandle>;
}) {
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  const trackRef = useRef<HTMLDivElement>(null);
  const thumbRef = useRef<HTMLDivElement>(null);
  const scrollTimerRef = useRef<number | undefined>(undefined);
  const dragRef = useRef<{ y: number; top: number } | null>(null);
  const rangeRef = useRef(0);
  const travelRef = useRef(0);
  const charWidthRef = useRef(7.2);

  const [findOpen, setFindOpen] = useState(false);
  const [focusTrigger, setFocusTrigger] = useState(0);
  const [rawQuery, setRawQuery] = useState('');
  const [effectiveQuery, setEffectiveQuery] = useState('');
  const [activeIndex, setActiveIndex] = useState(0);
  const [viewport, setViewport] = useState({ scrollTop: 0, scrollLeft: 0, clientHeight: 500 });

  // Measure monospace glyph width once for horizontal scroll-to-match calculation.
  useLayoutEffect(() => {
    const el = textareaRef.current;
    if (!el) return;
    const probe = document.createElement('span');
    probe.textContent = '0123456789';
    probe.style.cssText = 'position:fixed;visibility:hidden;white-space:pre;font:12px/20px var(--mono);';
    document.body.appendChild(probe);
    const width = probe.getBoundingClientRect().width / 10;
    probe.remove();
    if (width > 3 && width < 20) charWidthRef.current = width;
  }, []);

  // Debounce search computation only on very large files (> 100 KiB); small files stay synchronous.
  useEffect(() => {
    if (!findOpen || !rawQuery) {
      setEffectiveQuery('');
      return;
    }
    if (value.length < LARGE_TEXT_THRESHOLD) {
      setEffectiveQuery(rawQuery);
      return;
    }
    const timer = window.setTimeout(() => setEffectiveQuery(rawQuery), 60);
    return () => window.clearTimeout(timer);
  }, [rawQuery, findOpen, value.length]);

  // Only index lines & lowercase when search is active (0 overhead when search is closed!).
  const lineIndex = useMemo(() => (findOpen && effectiveQuery ? buildLineIndex(value) : null), [findOpen, effectiveQuery, value]);
  const lowerText = useMemo(() => (findOpen && effectiveQuery ? value.toLocaleLowerCase() : ''), [findOpen, effectiveQuery, value]);
  const matches = useMemo(
    () => (findOpen && effectiveQuery && lineIndex ? computeMatches(value, lowerText, effectiveQuery, lineIndex) : []),
    [findOpen, effectiveQuery, value, lowerText, lineIndex],
  );

  const scrollToMatch = useCallback((match: SearchMatch) => {
    const ta = textareaRef.current;
    if (!ta) return;
    const matchTop = PAD_TOP + match.line * LINE_HEIGHT;
    const matchBottom = matchTop + LINE_HEIGHT;
    const viewTop = ta.scrollTop;
    const viewHeight = ta.clientHeight;
    // Keep match below the top-right floating search bar safe zone!
    const safeTop = viewTop + FIND_SAFE_TOP_PX;
    const safeBottom = viewTop + viewHeight - 28;
    let nextTop = viewTop;
    if (matchTop < safeTop || matchBottom > safeBottom) {
      nextTop = Math.max(0, matchTop - Math.max(FIND_SAFE_TOP_PX + 12, Math.floor(viewHeight * 0.32)));
    }
    const matchX = PAD_LEFT + match.col * charWidthRef.current;
    let nextLeft = ta.scrollLeft;
    if (matchX < ta.scrollLeft + 24 || matchX > ta.scrollLeft + ta.clientWidth - 80) {
      nextLeft = Math.max(0, matchX - 60);
    }
    ta.scrollTop = nextTop;
    ta.scrollLeft = nextLeft;
    setViewport({ scrollTop: ta.scrollTop, scrollLeft: ta.scrollLeft, clientHeight: ta.clientHeight });
  }, []);

  // Automatically jump to the first match whenever the search query updates.
  const prevQueryRef = useRef('');
  useEffect(() => {
    if (!findOpen) {
      prevQueryRef.current = '';
      return;
    }
    if (matches.length === 0) {
      setActiveIndex(0);
      prevQueryRef.current = effectiveQuery;
      return;
    }
    if (prevQueryRef.current !== effectiveQuery) {
      prevQueryRef.current = effectiveQuery;
      setActiveIndex(0);
      scrollToMatch(matches[0]);
    } else if (activeIndex >= matches.length) {
      const clamped = matches.length - 1;
      setActiveIndex(clamped);
      scrollToMatch(matches[clamped]);
    }
  }, [findOpen, effectiveQuery, matches, activeIndex, scrollToMatch]);

  const goNext = useCallback(() => {
    if (matches.length === 0) return;
    setActiveIndex(current => {
      const next = (current + 1) % matches.length;
      scrollToMatch(matches[next]);
      return next;
    });
  }, [matches, scrollToMatch]);

  const goPrev = useCallback(() => {
    if (matches.length === 0) return;
    setActiveIndex(current => {
      const prev = (current - 1 + matches.length) % matches.length;
      scrollToMatch(matches[prev]);
      return prev;
    });
  }, [matches, scrollToMatch]);

  const closeFind = useCallback(() => {
    if (!findOpen) return false;
    const savedTop = textareaRef.current?.scrollTop ?? 0;
    const savedLeft = textareaRef.current?.scrollLeft ?? 0;
    const lastMatch = matches[activeIndex];
    setFindOpen(false);
    window.requestAnimationFrame(() => {
      const ta = textareaRef.current;
      if (!ta) return;
      if (lastMatch && lastMatch.start <= ta.value.length) {
        ta.setSelectionRange(lastMatch.start, lastMatch.end);
      }
      ta.focus({ preventScroll: true });
      ta.scrollTop = savedTop;
      ta.scrollLeft = savedLeft;
    });
    return true;
  }, [findOpen, matches, activeIndex]);

  const openOrToggleFind = useCallback(() => {
    if (findOpen) {
      closeFind();
      return;
    }
    const ta = textareaRef.current;
    if (ta && ta.selectionEnd > ta.selectionStart && ta.selectionEnd - ta.selectionStart <= 120) {
      const selected = ta.value.slice(ta.selectionStart, ta.selectionEnd);
      if (!selected.includes('\n') && !selected.includes('\r')) {
        setRawQuery(selected);
      }
    }
    setFindOpen(true);
    setFocusTrigger(v => v + 1);
  }, [findOpen, closeFind]);

  useImperativeHandle(editorRef, () => ({
    openOrToggleFind,
    closeFind,
    isFindOpen: () => findOpen,
    focusEditor: () => textareaRef.current?.focus({ preventScroll: true }),
  }), [openOrToggleFind, closeFind, findOpen]);

  // Custom scrollbar thumb sync matching ScrollArea styling.
  const moveThumb = useCallback(() => {
    const ta = textareaRef.current;
    const thumb = thumbRef.current;
    if (!ta || !thumb) return;
    const offset = rangeRef.current > 0 ? (ta.scrollTop * travelRef.current) / rangeRef.current : 0;
    thumb.style.transform = `translateY(${offset}px)`;
  }, []);

  const revealTrack = useCallback(() => {
    const track = trackRef.current;
    if (!track || track.hidden) return;
    track.dataset.visible = 'true';
    window.clearTimeout(scrollTimerRef.current);
    scrollTimerRef.current = window.setTimeout(() => {
      if (trackRef.current) trackRef.current.dataset.visible = 'false';
    }, 650);
  }, []);

  const measureScrollbar = useCallback(() => {
    const ta = textareaRef.current;
    const track = trackRef.current;
    const thumb = thumbRef.current;
    if (!ta || !track || !thumb) return;
    const height = ta.clientHeight;
    const scrollHeight = ta.scrollHeight;
    const size = Math.min(height, Math.max(24, (height * height) / Math.max(1, scrollHeight)));
    rangeRef.current = Math.max(0, scrollHeight - height);
    travelRef.current = Math.max(0, height - size);
    track.hidden = rangeRef.current <= 1;
    thumb.style.height = `${size}px`;
    moveThumb();
  }, [moveThumb]);

  useLayoutEffect(() => {
    const ta = textareaRef.current;
    if (!ta) return;
    const observer = new ResizeObserver(() => {
      measureScrollbar();
      setViewport({ scrollTop: ta.scrollTop, scrollLeft: ta.scrollLeft, clientHeight: ta.clientHeight });
    });
    observer.observe(ta);
    measureScrollbar();
    setViewport({ scrollTop: ta.scrollTop, scrollLeft: ta.scrollLeft, clientHeight: ta.clientHeight });
    return () => {
      observer.disconnect();
      window.clearTimeout(scrollTimerRef.current);
    };
  }, [measureScrollbar]);

  useLayoutEffect(() => {
    measureScrollbar();
  }, [value, measureScrollbar]);

  function onScroll() {
    const ta = textareaRef.current;
    if (!ta) return;
    moveThumb();
    revealTrack();
    if (findOpen && effectiveQuery) {
      setViewport({ scrollTop: ta.scrollTop, scrollLeft: ta.scrollLeft, clientHeight: ta.clientHeight });
    }
  }

  function startDrag(event: PointerEvent<HTMLDivElement>) {
    if (event.button !== 0 || !textareaRef.current) return;
    event.preventDefault();
    event.currentTarget.setPointerCapture(event.pointerId);
    dragRef.current = { y: event.clientY, top: textareaRef.current.scrollTop };
    event.currentTarget.dataset.dragging = 'true';
  }

  function moveDrag(event: PointerEvent<HTMLDivElement>) {
    if (!dragRef.current || !travelRef.current || !textareaRef.current) return;
    textareaRef.current.scrollTop =
      dragRef.current.top + ((event.clientY - dragRef.current.y) * rangeRef.current) / travelRef.current;
  }

  // Render virtualized visible-window highlights ONLY for visible lines (~30–40 DOM nodes max even on 100,000-line files!).
  const highlightLines = useMemo(() => {
    if (!findOpen || !effectiveQuery || !lineIndex || matches.length === 0) return null;
    const firstLine = Math.max(0, Math.floor((viewport.scrollTop - PAD_TOP) / LINE_HEIGHT) - 1);
    const visibleCount = Math.ceil(viewport.clientHeight / LINE_HEIGHT) + 3;
    const lastLine = Math.min(lineIndex.starts.length - 1, firstLine + visibleCount);

    // Binary search first match with line >= firstLine.
    let lo = 0;
    let hi = matches.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if (matches[mid].line < firstLine) lo = mid + 1;
      else hi = mid;
    }

    const lineMatches = new Map<number, { start: number; end: number; isActive: boolean }[]>();
    for (let idx = lo; idx < matches.length && matches[idx].line <= lastLine; idx++) {
      const m = matches[idx];
      const arr = lineMatches.get(m.line);
      const item = { start: m.start, end: m.end, isActive: idx === activeIndex };
      if (arr) arr.push(item);
      else lineMatches.set(m.line, [item]);
    }

    const offsetTop = PAD_TOP + firstLine * LINE_HEIGHT - viewport.scrollTop;
    const rows: ReactNode[] = [];

    for (let lineNo = firstLine; lineNo <= lastLine; lineNo++) {
      const items = lineMatches.get(lineNo);
      if (!items) {
        rows.push(<div key={lineNo} className="vle-line">{'\u00A0'}</div>);
        continue;
      }
      const lineStart = lineIndex.starts[lineNo];
      const lineEnd = lineIndex.ends[lineNo];
      const segments: ReactNode[] = [];
      let cursor = lineStart;
      for (let i = 0; i < items.length; i++) {
        const m = items[i];
        if (m.start > cursor) {
          segments.push(value.slice(cursor, m.start));
        }
        segments.push(
          <mark key={i} className={m.isActive ? 'editor-match active' : 'editor-match'}>
            {value.slice(m.start, m.end)}
          </mark>,
        );
        cursor = m.end;
      }
      if (cursor < lineEnd) {
        segments.push(value.slice(cursor, lineEnd));
      }
      rows.push(<div key={lineNo} className="vle-line">{segments}</div>);
    }

    return <div
      className="vle-backdrop-inner"
      style={{ transform: `translate(${-viewport.scrollLeft}px, ${offsetTop}px)` }}
    >{rows}</div>;
  }, [findOpen, effectiveQuery, lineIndex, matches, activeIndex, viewport, value]);

  return <div className="vle-shell">
    <EditorFindBar
      open={findOpen}
      query={rawQuery}
      activeIndex={activeIndex}
      totalMatches={matches.length}
      onQueryChange={setRawQuery}
      onPrev={goPrev}
      onNext={goNext}
      onClose={closeFind}
      focusTrigger={focusTrigger}
    />
    {highlightLines && <div className="vle-backdrop" aria-hidden="true">{highlightLines}</div>}
    <textarea
      ref={textareaRef}
      className="vle-textarea"
      aria-label={label}
      spellCheck={false}
      autoCapitalize="off"
      autoCorrect="off"
      wrap="off"
      value={value}
      disabled={disabled}
      placeholder={placeholder}
      onChange={event => onChange(event.target.value)}
      onScroll={onScroll}
    />
    <div ref={trackRef} className="scroll-track vle-track" aria-hidden="true" hidden>
      <div
        ref={thumbRef}
        className="scroll-thumb"
        onPointerDown={startDrag}
        onPointerMove={moveDrag}
        onPointerLeave={revealTrack}
        onLostPointerCapture={event => {
          dragRef.current = null;
          delete event.currentTarget.dataset.dragging;
          revealTrack();
        }}
      />
    </div>
  </div>;
}
