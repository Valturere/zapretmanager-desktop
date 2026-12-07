import { useLayoutEffect, useRef } from 'react';
import type { PointerEvent, ReactNode } from 'react';

// Adapted from FrameFlow's src/app/ui/Controls.tsx (GPL-3.0).
export function ScrollArea({ children, label, className = '', tabIndex = 0 }: {
  children: ReactNode; label: string; className?: string; tabIndex?: number;
}) {
  const viewport = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const track = useRef<HTMLDivElement>(null);
  const thumb = useRef<HTMLDivElement>(null);
  const timer = useRef<number>(undefined);
  const drag = useRef<{ y: number; top: number }>(null);
  const range = useRef(0);
  const travel = useRef(0);

  function moveThumb() {
    const offset = range.current > 0 ? viewport.current!.scrollTop * travel.current / range.current : 0;
    thumb.current!.style.transform = `translateY(${offset}px)`;
  }

  function measure() {
    const view = viewport.current!;
    const height = view.clientHeight;
    const scrollHeight = view.scrollHeight;
    const size = Math.min(height, Math.max(24, height * height / Math.max(1, scrollHeight)));
    range.current = scrollHeight - height;
    travel.current = height - size;
    track.current!.hidden = range.current <= 1;
    thumb.current!.style.height = size + 'px';
    moveThumb();
  }

  function reveal() {
    if (!track.current || track.current.hidden) return;
    track.current.dataset.visible = 'true';
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => {
      if (track.current) track.current.dataset.visible = 'false';
    }, 650);
  }

  useLayoutEffect(() => {
    const observer = new ResizeObserver(measure);
    observer.observe(viewport.current!);
    observer.observe(content.current!);
    measure();
    return () => { observer.disconnect(); window.clearTimeout(timer.current); };
  }, []);

  function startDrag(event: PointerEvent<HTMLDivElement>) {
    if (event.button !== 0) return;
    event.preventDefault();
    event.currentTarget.setPointerCapture(event.pointerId);
    drag.current = { y: event.clientY, top: viewport.current!.scrollTop };
    event.currentTarget.dataset.dragging = 'true';
  }

  function moveDrag(event: PointerEvent<HTMLDivElement>) {
    if (!drag.current) return;
    if (!travel.current) return;
    viewport.current!.scrollTop = drag.current.top + (event.clientY - drag.current.y) * range.current / travel.current;
  }

  return <div className={'scroll-area ' + className}>
    <div ref={viewport} tabIndex={tabIndex} aria-label={label} className="scroll-viewport"
      onScroll={() => { moveThumb(); reveal(); }}>
      <div ref={content} className="scroll-content">{children}</div>
    </div>
    <div ref={track} className="scroll-track" aria-hidden="true" hidden>
      <div ref={thumb} className="scroll-thumb" onPointerDown={startDrag} onPointerMove={moveDrag}
        onPointerLeave={reveal} onLostPointerCapture={event => {
          drag.current = null; delete event.currentTarget.dataset.dragging; reveal();
        }} />
    </div>
  </div>;
}
