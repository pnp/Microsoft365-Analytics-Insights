import { describe, expect, it } from 'vitest';
import { findOccurrences } from './conversationText';

const marked = (text: string, search: string) =>
  findOccurrences(text, search).map(({ start, end }) => text.slice(start, end));

describe('findOccurrences', () => {
  it('ignores case and accents, and marks the words as they are written', () => {
    expect(marked('Le Café BUDGET et le cafe', 'CAFÉ budget')).toEqual(['Café BUDGET']);
    expect(marked('Le Café et le cafe', 'cafe')).toEqual(['Café', 'cafe']);
  });

  it('keeps an accent written as its own code point with the letter it sits on', () => {
    expect(marked('Cafe\u0301 au lait', 'café')).toEqual(['Cafe\u0301']);
  });

  it('stays in step with the original text after a character outside the Basic Multilingual Plane', () => {
    expect(findOccurrences('\u{1F600} the budget', 'budget')).toEqual([{ start: 7, end: 13 }]);
  });

  it('treats any run of whitespace as one space', () => {
    expect(marked('the\n  budget plan', 'the   budget')).toEqual(['the\n  budget']);
  });

  it('finds nothing for a blank search', () => {
    expect(findOccurrences('budget', '   ')).toEqual([]);
  });
});
