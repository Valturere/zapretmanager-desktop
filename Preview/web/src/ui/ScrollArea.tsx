import { useLayoutEffect, useRef, useState } from 'react';
import type { PointerEvent, ReactNode } from 'react';

// Adapted from FrameFlow's src/app/ui/Controls.tsx (GPL-3.0).
export function ScrollArea({ children, label, className = '', tabIndex = 0 }: {
  children: ReactNode; label: string; className?: string; tabIndex?: number;
}) {
  const viewport = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const thumb = useRef<HTMLDivElement>(null);
  const timer = useRef<number>(undefined);
  const drag = useRef<{ y: number; top: number }>(null);
  const thumbSize = useRef(24);
  const [overflow, setOverflow] = useState(false);
  const [visible, setVisible] = useState(false);
  const [hover, setHover] = useState(false);
  const [dragging, setDragging] = useState(false);

  function measure() {
    const view = viewport.current!;
    const height = view.clientHeight;
    const range = view.scrollHeight - height;
    thumbSize.current = Math.min(height, Math.max(24, height * height / Math.max(1, view.scrollHeight)));
    setOverflow(range > 1);
    if (thumb.current) {
      thumb.current.style.height = thumbSize.current + 'px';
      thumb.current.style.transform = `translateY(${range > 0 ? view.scrollTop / range * (height - thumbSize.current) : 0}px)`;
    }
  }

  function reveal() {
    setVisible(true);
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => setVisible(false), 650);
  }

  useLayoutEffect(() => {
    const observer = new ResizeObserver(measure);
    observer.observe(viewport.current!);
    observer.observe(content.current!);
    measure();
    return () => { observer.disconnect(); window.clearTimeout(timer.current); };
  }, []);

  useLayoutEffect(measure, [overflow]);

  function startDrag(event: PointerEvent<HTMLDivElement>) {
    if (event.button !== 0) return;
    event.preventDefault();
    event.currentTarget.setPointerCapture(event.pointerId);
    drag.current = { y: event.clientY, top: viewport.current!.scrollTop };
    setDragging(true);
  }

  function moveDrag(event: PointerEvent<HTMLDivElement>) {
    if (!drag.current) return;
    const view = viewport.current!;
    const scale = (view.scrollHeight - view.clientHeight) / Math.max(1, view.clientHeight - thumbSize.current);
    view.scrollTop = drag.current.top + (event.clientY - drag.current.y) * scale;
  }

  return <div className={'scroll-area ' + className}>
    <div ref={viewport} tabIndex={tabIndex} aria-label={label} className="scroll-viewport"
      onScroll={() => { measure(); reveal(); }}>
      <div ref={content} className="scroll-content">{children}</div>
    </div>
    {overflow && <div className="scroll-track" aria-hidden="true" data-visible={visible || hover || dragging}
      onPointerEnter={() => setHover(true)} onPointerLeave={() => { setHover(false); reveal(); }}>
      <div ref={thumb} className="scroll-thumb" onPointerDown={startDrag} onPointerMove={moveDrag}
        onLostPointerCapture={() => { drag.current = null; setDragging(false); reveal(); }}/>
    </div>}
  </div>;
}
