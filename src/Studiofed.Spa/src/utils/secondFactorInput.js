// For a field that takes an app code or a recovery code. Recovery codes have letters, which a numeric keypad lacks;
// phones still offer the app's code with this autocomplete value.
export const secondFactorInput = {
  type: 'text',
  inputMode: 'text',
  autoComplete: 'one-time-code',
  autoCapitalize: 'characters',
  autoCorrect: 'off',
  spellCheck: false,
};
