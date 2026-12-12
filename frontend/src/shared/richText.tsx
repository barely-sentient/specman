import type { ReactNode } from "react";

/**
 * Basic rich text: **bold**, *italic*, `code`, line breaks and "- " bullets.
 * Rendered as React text/elements only — never innerHTML — so descriptions
 * cannot inject markup.
 */
export function RichText({ text }: { text: string }) {
  if (!text.trim()) return null;
  const lines = text.split("\n");
  return (
    <div className="rich-text">
      {lines.map((line, i) => {
        const bullet = /^\s*[-•]\s+(.*)$/.exec(line);
        const content = bullet ? bullet[1] ?? "" : line;
        return (
          <p key={i} className={bullet ? "rich-ul" : undefined}>
            {bullet ? <span className="rich-bullet">• </span> : null}
            {renderInline(content)}
            <br />
          </p>
        );
      })}
    </div>
  );
}

function renderInline(text: string): ReactNode[] {
  const parts: ReactNode[] = [];
  const pattern = /(\*\*[^*]+\*\*|\*[^*\n]+\*|`[^`\n]+`)/g;
  let last = 0;
  let key = 0;
  for (const match of text.matchAll(pattern)) {
    const idx = match.index ?? 0;
    if (idx > last) parts.push(text.slice(last, idx));
    const token = match[0] ?? "";
    if (token.startsWith("**")) parts.push(<strong key={key++}>{token.slice(2, -2)}</strong>);
    else if (token.startsWith("*")) parts.push(<em key={key++}>{token.slice(1, -1)}</em>);
    else if (token.startsWith("`")) parts.push(<code key={key++}>{token.slice(1, -1)}</code>);
    last = idx + token.length;
  }
  if (last < text.length) parts.push(text.slice(last));
  return parts.length ? parts : [text];
}

/** Wrap the current selection in a textarea with markdown markers (toolbar B/I/Code). */
export function wrapSelection(id: string, marker: string): string | null {
  const el = document.getElementById(id) as HTMLTextAreaElement | null;
  if (!el) return null;
  const { selectionStart: start, selectionEnd: end, value } = el;
  if (start === end) {
    const next = value.slice(0, start) + marker + marker + value.slice(end);
    requestAnimationFrame(() => {
      el.focus();
      el.setSelectionRange(start + marker.length, start + marker.length);
    });
    return next;
  }
  const next = value.slice(0, start) + marker + value.slice(start, end) + marker + value.slice(end);
  requestAnimationFrame(() => {
    el.focus();
    el.setSelectionRange(start + marker.length, end + marker.length);
  });
  return next;
}
