export const MAX_SEARCH_MATCHES = 100_000;

export interface SearchMatch {
  start: number;
  end: number;
  line: number;
  col: number;
}

export interface LineIndex {
  starts: number[];
  ends: number[];
}

export interface SearchMatchResult {
  matches: SearchMatch[];
  capped: boolean;
}

export function buildLineIndex(text: string): LineIndex {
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

export function findLineForOffset(starts: number[], offset: number): number {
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

/**
 * Computes up to `maxMatches` match positions while performing an O(1) lookahead
 * for match #(maxMatches + 1) so the UI never displays a truncated limit as an exact total.
 */
export function computeSearchMatches(
  lowerText: string,
  query: string,
  lineIndex: LineIndex,
  maxMatches = MAX_SEARCH_MATCHES,
): SearchMatchResult {
  if (!query) return { matches: [], capped: false };
  const needle = query.toLocaleLowerCase();
  if (!needle) return { matches: [], capped: false };

  const matches: SearchMatch[] = [];
  let pos = 0;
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

  const capped =
    matches.length === maxMatches &&
    pos <= lowerText.length - needle.length &&
    lowerText.indexOf(needle, pos) >= 0;

  return { matches, capped };
}

export function formatFindCounter(activeIndex: number, totalMatches: number, capped: boolean): string {
  if (totalMatches === 0) return '0/0';
  const totalLabel = capped ? `${totalMatches.toLocaleString('ru-RU')}+` : String(totalMatches);
  return `${activeIndex + 1}/${totalLabel}`;
}
