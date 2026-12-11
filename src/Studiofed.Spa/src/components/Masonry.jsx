import { useEffect, useRef, useState } from 'react';

// Places each item in the shortest column, so the wall reads left to right with the newest items across the top.
// CSS columns would instead fill the first column top to bottom before starting the next. Placement uses each
// item's aspect ratio (width / height), so it is settled before any image loads.
export function Masonry({ items, getAspectRatio, renderItem, minColumnWidth = 280, gap = 16 }) {
  const ref = useRef(null);
  const [width, setWidth] = useState(0);

  useEffect(() => {
    const element = ref.current;
    if (!element) return undefined;
    const observer = new ResizeObserver(([entry]) => setWidth(entry.contentRect.width));
    observer.observe(element);
    return () => observer.disconnect();
  }, []);

  const count = Math.max(1, Math.floor((width + gap) / (minColumnWidth + gap)));
  const columnWidth = width > 0 ? (width - gap * (count - 1)) / count : minColumnWidth;
  const columns = Array.from({ length: count }, () => ({ height: 0, entries: [] }));
  items.forEach((item, index) => {
    // ties go to the leftmost column
    const shortest = columns.reduce((best, column) => (column.height < best.height ? column : best));
    shortest.entries.push({ item, index });
    shortest.height += 1 / getAspectRatio(item) + gap / columnWidth;
  });

  return (
    <div ref={ref} className="masonry-wall" style={{ gap }}>
      {/* nothing until measured, so the first paint isn't a single column */}
      {width > 0 && columns.map((column, i) => (
        <div key={i} className="masonry-wall__column" style={{ gap }}>
          {column.entries.map(({ item, index }) => renderItem(item, index, columnWidth))}
        </div>
      ))}
    </div>
  );
}
