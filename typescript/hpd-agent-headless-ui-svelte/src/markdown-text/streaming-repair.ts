/**
 * Closes the markdown a streaming reply has opened but not yet closed, so a half-written reply renders as it will
 * when finished instead of showing raw syntax: `**bold` reads as bold, an unfinished link reads as its text, and an
 * open code fence reads as code. Only the end of the text changes; finished text is left as it is.
 *
 * A Mermaid or math fence is left open: drawing half a diagram or formula fails, so it shows as code until its
 * closing fence arrives.
 */
export function repairStreamingMarkdown(source: string): string {
  if (source === '') return source;

  const fence = openFence(source);
  if (fence) {
    if (/^(mermaid|math|latex|katex)\b/i.test(fence.info)) return source;
    return `${source}${source.endsWith('\n') ? '' : '\n'}${fence.marker}`;
  }

  // Only the last block can be unfinished: everything before a blank line is settled.
  const blockStart = lastBlockStart(source);
  const head = source.slice(0, blockStart);
  const block = source.slice(blockStart);
  return head + repairBlock(block);
}

interface Fence { marker: string; info: string }

/** The fence still open at the end of the text, if any. */
function openFence(source: string): Fence | null {
  let open: Fence | null = null;
  for (const line of source.split('\n')) {
    const match = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
    if (!match) continue;
    const marker = match[1]!;
    if (!open) {
      // A backtick fence's info string may not contain a backtick.
      if (marker[0] === '`' && match[2]!.includes('`')) continue;
      open = { marker, info: match[2]!.trim() };
    } else if (marker[0] === open.marker[0] && marker.length >= open.marker.length && match[2]!.trim() === '') {
      open = null;
    }
  }
  return open;
}

function lastBlockStart(source: string): number {
  const index = source.lastIndexOf('\n\n');
  return index === -1 ? 0 : index + 2;
}

function repairBlock(block: string): string {
  let text = dropUnfinishedLink(block);

  // An odd backtick leaves inline code open; inside it nothing else is markdown.
  if (singleBacktickCount(text) % 2 === 1) return `${text}\``;

  text = dropDanglingOpener(text);
  const plain = text.replace(/`[^`]*`/g, match => ' '.repeat(match.length));
  const closers: { at: number; marker: string }[] = [];
  for (const marker of ['**', '__', '~~']) {
    const positions = markerPositions(plain, marker);
    if (positions.length % 2 === 1) closers.push({ at: positions.at(-1)!, marker });
  }
  // A single * is emphasis unless it is part of ** or starts a list item.
  const singles = markerPositions(plain.replace(/\*\*/g, '  ').replace(/^(\s*)\*(?=\s)/gm, '$1 '), '*');
  if (singles.length % 2 === 1) closers.push({ at: singles.at(-1)!, marker: '*' });

  // Close the most recently opened first, so `**a *b` becomes `**a *b***`.
  closers.sort((left, right) => right.at - left.at);
  if (closers.length === 0) return text;
  return text.replace(/\s+$/, '') + closers.map(closer => closer.marker).join('');
}

/** `[text](https://ex` and `[text` read as `text`; an image still being written is left out. */
function dropUnfinishedLink(block: string): string {
  const image = /!\[[^\]]*(\]\([^)]*)?$/.exec(block);
  if (image) return block.slice(0, image.index);
  const target = /\[([^\]]*)\]\([^)]*$/.exec(block);
  if (target) return block.slice(0, target.index) + target[1];
  const label = /\[([^\]]*)$/.exec(block);
  if (label) return block.slice(0, label.index) + label[1];
  return block;
}

/** An emphasis marker with nothing after it yet: `text **` would otherwise close into `text ****`. */
function dropDanglingOpener(text: string): string {
  return text.replace(/(^|\s)(\*\*|__|~~|\*)\s*$/, '$1');
}

function markerPositions(text: string, marker: string): number[] {
  const positions: number[] = [];
  for (let index = text.indexOf(marker); index !== -1; index = text.indexOf(marker, index + marker.length)) {
    if (text[index - 1] === '\\') continue;
    positions.push(index);
  }
  return positions;
}

/** Unescaped single backticks; longer runs are rare in replies and left alone. */
function singleBacktickCount(text: string): number {
  return [...text.matchAll(/`+/g)].filter(match => match[0].length === 1 && text[match.index! - 1] !== '\\').length;
}
