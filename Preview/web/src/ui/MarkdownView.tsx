import { ArrowUpRight } from 'lucide-react';
import type { ReactNode } from 'react';
import { sendToHost } from '../contract';
import type { LinkId } from '../model';

const ALLOWLISTED_URLS: Record<string, LinkId> = {
  'https://github.com/Valturere/zapretmanager-desktop': 'project',
  'https://github.com/Valturere/zapretmanager-desktop/releases': 'manager',
  'https://github.com/Valturere/zapretmanager-desktop/blob/main/LICENSE': 'license',
  'https://github.com/Flowseal/zapret-discord-youtube': 'flowsealZapret',
  'https://github.com/Flowseal/zapret-discord-youtube/releases': 'zapret',
  'https://github.com/Flowseal/tg-ws-proxy': 'flowsealTelegram',
  'https://github.com/Flowseal/tg-ws-proxy/releases': 'telegram',
  'https://github.com/Flowseal/tg-ws-proxy/blob/main/docs/RU/CfProxy.md': 'guide',
  'https://github.com/bol-van/zapret': 'bolvanZapret',
  'https://github.com/bol-van/zapret2': 'bolvanZapret2',
  'https://github.com/basil00/WinDivert': 'windivert',
  'https://github.com/hyperion-cs/dpi-checkers': 'hyperion',
  'https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT': 'dotnetNotices',
};

function renderLink(label: string, url: string, key: string): ReactNode {
  const normalized = url.replace(/[.,);]+$/, '');
  const linkId = ALLOWLISTED_URLS[normalized];
  if (!linkId) {
    return <span key={key} className="md-plain-url">{label}</span>;
  }
  return <button key={key} type="button" className="md-link"
    onClick={() => sendToHost({ type: 'openLink', id: linkId })}>
    <span>{label}</span><ArrowUpRight size={12} aria-hidden />
  </button>;
}

/**
 * Pure React inline markdown parser: supports **bold**, `code`, [text](https://...), and bare https://... URLs.
 * Never evaluates raw HTML and never uses dangerouslySetInnerHTML.
 */
function renderInline(text: string, prefix: string): ReactNode[] {
  const nodes: ReactNode[] = [];
  const pattern = /(\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\(https:\/\/[^\s)]+\)|https:\/\/[^\s<>)]+)/g;
  let lastIndex = 0;
  let match: RegExpExecArray | null;
  let idx = 0;

  while ((match = pattern.exec(text)) !== null) {
    if (match.index > lastIndex) {
      nodes.push(text.slice(lastIndex, match.index));
    }

    const token = match[0];
    const key = `${prefix}-${idx++}`;
    if (token.startsWith('**') && token.endsWith('**')) {
      nodes.push(<strong key={key}>{token.slice(2, -2)}</strong>);
    } else if (token.startsWith('`') && token.endsWith('`')) {
      nodes.push(<code key={key} className="md-inline-code">{token.slice(1, -1)}</code>);
    } else if (token.startsWith('[')) {
      const sep = token.indexOf('](');
      const label = token.slice(1, sep);
      const url = token.slice(sep + 2, -1);
      nodes.push(renderLink(label, url, key));
    } else if (token.startsWith('https://')) {
      const clean = token.replace(/[.,);]+$/, '');
      const trailing = token.slice(clean.length);
      nodes.push(renderLink(clean, clean, key));
      if (trailing) nodes.push(trailing);
    } else {
      nodes.push(token);
    }

    lastIndex = match.index + token.length;
  }

  if (lastIndex < text.length) {
    nodes.push(text.slice(lastIndex));
  }
  return nodes;
}

type Block =
  | { kind: 'heading'; level: number; text: string }
  | { kind: 'hr' }
  | { kind: 'code'; text: string }
  | { kind: 'paragraph'; text: string }
  | { kind: 'list'; ordered: boolean; items: string[][] };

function parseMarkdown(source: string): Block[] {
  const lines = source.replace(/\r\n/g, '\n').replace(/\r/g, '\n').split('\n');
  const blocks: Block[] = [];
  let i = 0;

  while (i < lines.length) {
    const raw = lines[i];
    const trimmed = raw.trim();

    if (!trimmed) {
      i++;
      continue;
    }

    if (trimmed.startsWith('```')) {
      const codeLines: string[] = [];
      i++;
      while (i < lines.length && !lines[i].trim().startsWith('```')) {
        codeLines.push(lines[i]);
        i++;
      }
      if (i < lines.length) i++;
      blocks.push({ kind: 'code', text: codeLines.join('\n') });
      continue;
    }

    if (/^-{3,}$/.test(trimmed) || /^\*{3,}$/.test(trimmed)) {
      blocks.push({ kind: 'hr' });
      i++;
      continue;
    }

    const heading = /^(#{1,4})\s+(.+)$/.exec(trimmed);
    if (heading) {
      blocks.push({ kind: 'heading', level: heading[1].length, text: heading[2].trim() });
      i++;
      continue;
    }

    const unordered = /^[-*]\s+(.+)$/.exec(trimmed);
    const ordered = /^\d+\.\s+(.+)$/.exec(trimmed);
    if (unordered || ordered) {
      const isOrdered = Boolean(ordered);
      const items: string[][] = [];
      while (i < lines.length) {
        const line = lines[i];
        const t = line.trim();
        if (!t) break;
        const nextItem = isOrdered ? /^\d+\.\s+(.+)$/.exec(t) : /^[-*]\s+(.+)$/.exec(t);
        if (nextItem && !/^\s{2,}/.test(line)) {
          items.push([nextItem[1]]);
          i++;
          continue;
        }
        // Nested sub-bullet or continuation line indented under current list item
        if (/^\s{2,}/.test(line) && items.length > 0) {
          const sub = /^[-*]\s+(.+)$/.exec(t);
          items[items.length - 1].push(sub ? sub[1] : t);
          i++;
          continue;
        }
        break;
      }
      blocks.push({ kind: 'list', ordered: isOrdered, items });
      continue;
    }

    const paraLines: string[] = [];
    while (i < lines.length) {
      const t = lines[i].trim();
      if (!t || t.startsWith('```') || /^#{1,4}\s+/.test(t) || /^-{3,}$/.test(t) || /^[-*]\s+/.test(t) || /^\d+\.\s+/.test(t)) {
        break;
      }
      paraLines.push(t);
      i++;
    }
    if (paraLines.length > 0) {
      blocks.push({ kind: 'paragraph', text: paraLines.join(' ') });
    }
  }

  return blocks;
}

export function MarkdownView({ content }: { content: string }) {
  const blocks = parseMarkdown(content);
  return <div className="md-doc">
    {blocks.map((block, index) => {
      const key = `md-${index}`;
      switch (block.kind) {
        case 'heading': {
          if (block.level === 1) return <h3 key={key} className="md-h1">{renderInline(block.text, key)}</h3>;
          if (block.level === 2) return <h4 key={key} className="md-h2">{renderInline(block.text, key)}</h4>;
          return <h5 key={key} className="md-h3">{renderInline(block.text, key)}</h5>;
        }
        case 'hr':
          return <hr key={key} className="md-hr" />;
        case 'code':
          return <pre key={key} className="md-code"><code>{block.text}</code></pre>;
        case 'paragraph':
          return <p key={key} className="md-p">{renderInline(block.text, key)}</p>;
        case 'list': {
          const Tag = block.ordered ? 'ol' : 'ul';
          return <Tag key={key} className="md-list">
            {block.items.map((lines, itemIdx) => <li key={`${key}-li-${itemIdx}`}>
              <div>{renderInline(lines[0], `${key}-li-${itemIdx}-0`)}</div>
              {lines.length > 1 && <ul className="md-sublist">
                {lines.slice(1).map((subLine, subIdx) => (
                  <li key={`${key}-li-${itemIdx}-sub-${subIdx}`}>{renderInline(subLine, `${key}-sub-${itemIdx}-${subIdx}`)}</li>
                ))}
              </ul>}
            </li>)}
          </Tag>;
        }
      }
    })}
  </div>;
}
