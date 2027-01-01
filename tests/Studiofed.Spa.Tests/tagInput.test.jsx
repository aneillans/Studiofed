import { expect, it } from 'vitest';
import { useState } from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { TagInput } from '../../src/Studiofed.Spa/src/components/PostFields';

function Tags() {
  const [tags, setTags] = useState([]);
  return <><TagInput id="t" tags={tags} onChange={setTags} /><output>{tags.join()}</output></>;
}

it('adds a tag on Enter, but not on the Enter that confirms composed text', () => {
  render(<Tags />);
  const input = screen.getByRole('textbox');
  fireEvent.change(input, { target: { value: 'にほん' } });
  fireEvent.keyDown(input, { key: 'Enter', isComposing: true });
  fireEvent.keyDown(input, { key: 'Enter', keyCode: 229 });
  fireEvent.keyDown(input, { key: ',', isComposing: true });
  expect(screen.getByRole('status').textContent).toBe('');
  expect(input.value).toBe('にほん');

  fireEvent.keyDown(input, { key: 'Enter', keyCode: 13 });
  expect(screen.getByRole('status').textContent).toBe('にほん');
  expect(input.value).toBe('');
});
