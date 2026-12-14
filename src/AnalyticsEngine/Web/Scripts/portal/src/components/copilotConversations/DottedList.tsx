import { Fragment, type ReactNode } from 'react';

/** Short facts on one line, separated by a middle dot that is only drawn: a screen reader reads the facts alone. */
export default function DottedList({ items, className, id }: { items: ReactNode[]; className?: string; id?: string }) {
  const shown = items.filter((item) => item != null && item !== false && item !== '');
  return (
    <div id={id} className={className}>
      {shown.map((item, index) => (
        <Fragment key={index}>
          {index > 0 && <span aria-hidden>·</span>}
          {item}
        </Fragment>
      ))}
    </div>
  );
}
