// Whether a key press belongs to text being composed with an input method, where Enter confirms the text. In some browsers
// that Enter arrives once composing has ended, with only the deprecated keyCode 229 to tell it from a plain one.
export function isComposing(e) {
  return Boolean(e.nativeEvent?.isComposing) || e.keyCode === 229;
}
