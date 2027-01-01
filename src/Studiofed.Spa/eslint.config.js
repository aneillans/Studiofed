import js from '@eslint/js';
import globals from 'globals';
import jsxA11y from 'eslint-plugin-jsx-a11y';
import reactHooks from 'eslint-plugin-react-hooks';
import reactRefresh from 'eslint-plugin-react-refresh';

export default [
  {
    ignores: ['dist/**', 'test-results/**'],
  },
  {
    files: ['**/*.{js,jsx}'],
    languageOptions: {
      ecmaVersion: 'latest',
      sourceType: 'module',
      parserOptions: {
        ecmaFeatures: {
          jsx: true,
        },
      },
      globals: globals.browser,
    },
    plugins: {
      'jsx-a11y': jsxA11y,
      'react-hooks': reactHooks,
      'react-refresh': reactRefresh,
    },
    rules: {
      ...js.configs.recommended.rules,
      ...reactHooks.configs.recommended.rules,
      ...jsxA11y.flatConfigs.recommended.rules,
      // Checkbox labels have their text a few elements down.
      'jsx-a11y/label-has-associated-control': ['error', { depth: 4 }],
      'react-hooks/purity': 'off',
      'react-hooks/set-state-in-effect': 'off',
      'react-refresh/only-export-components': 'off',
      'no-unused-vars': ['error', { argsIgnorePattern: '^_' }],
      // Storage can be blocked, and throws when it is.
      'no-restricted-globals': ['error', ...['localStorage', 'sessionStorage'].map(name => ({ name, message: 'Use src/storage.js.' }))],
      'no-restricted-properties': ['error', ...['window', 'globalThis', 'self'].flatMap(object =>
        ['localStorage', 'sessionStorage'].map(property => ({ object, property, message: 'Use src/storage.js.' })))],
    },
  },
  {
    files: ['*.config.js'],
    languageOptions: { globals: globals.node },
  },
  {
    files: ['src/storage.js'],
    rules: { 'no-restricted-properties': 'off' },
  },
];
