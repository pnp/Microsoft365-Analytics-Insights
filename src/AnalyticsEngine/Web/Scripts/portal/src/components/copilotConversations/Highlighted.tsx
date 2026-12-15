import { useMemo, type ReactNode } from 'react';
import { makeStyles, tokens } from '@fluentui/react-components';
import { findOccurrences } from './conversationText';

const useStyles = makeStyles({
  mark: {
    backgroundColor: tokens.colorPaletteYellowBackground2,
    color: tokens.colorNeutralForeground1,
    borderRadius: tokens.borderRadiusSmall,
    boxShadow: `0 0 0 1px ${tokens.colorPaletteYellowBorder2}`,
  },
});

/** The `<mark>` the page highlights search words with. */
export function useMarkClassName(): string {
  return useStyles().mark;
}

/**
 * Text with every occurrence of `search` marked. Built from text nodes, never markup: the text is a Copilot message or a
 * model's summary, and neither is trusted.
 */
export default function Highlighted({ text, search }: { text: string; search?: string }) {
  const mark = useMarkClassName();
  const ranges = useMemo(() => (search ? findOccurrences(text, search) : []), [text, search]);
  if (ranges.length === 0) return <>{text}</>;

  const parts: ReactNode[] = [];
  let at = 0;
  for (const range of ranges) {
    if (range.start > at) parts.push(text.slice(at, range.start));
    parts.push(
      <mark key={range.start} className={mark}>
        {text.slice(range.start, range.end)}
      </mark>,
    );
    at = range.end;
  }
  if (at < text.length) parts.push(text.slice(at));
  return <>{parts}</>;
}
