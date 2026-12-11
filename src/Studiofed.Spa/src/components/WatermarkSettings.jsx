import { LICENSES } from '../config/licenses';

const POSITIONS = [
  { value: 'bottom-left', label: 'Left' },
  { value: 'bottom-center', label: 'Centre' },
  { value: 'bottom-right', label: 'Right' },
];

const STYLES = [
  { value: 'strip', label: 'Strip', hint: 'A dark band across the whole bottom edge.' },
  { value: 'box', label: 'Box', hint: 'A small dark box behind the text only.' },
  { value: 'shadow', label: 'Shadow', hint: 'White text with a soft shadow, nothing behind it.' },
];

const SIZES = [
  { value: 'small', label: 'Small' },
  { value: 'medium', label: 'Medium' },
  { value: 'large', label: 'Large' },
];

function Choice({ label, options, value, onChange }) {
  return (
    <div className="field">
      <span className="field-label">{label}</span>
      <div className="row" role="group" aria-label={label}>
        {options.map(o => (
          <button
            key={o.value}
            type="button"
            className={`chip${value === o.value ? ' is-on' : ''}`}
            aria-pressed={value === o.value}
            onClick={() => onChange(o.value)}
          >
            {o.label}
          </button>
        ))}
      </div>
    </div>
  );
}

// Where and how the watermark is drawn, with a sketch of the result (using the default licence). Changing any of it replaces the watermarked
// copies of every photo (the server deletes the old ones).
export function WatermarkSettings({ settings, onChange, username }) {
  const license = LICENSES.find(l => l.code === settings.defaultLicense);
  const parts = [
    settings.watermarkHandle && `@${username}@${window.location.hostname}`,
    settings.watermarkLicense && license?.label,
  ].filter(Boolean);
  const style = STYLES.find(s => s.value === settings.watermarkStyle);

  return (
    <div className="stack stack--sm">
      <Choice label="Position" options={POSITIONS} value={settings.watermarkPosition} onChange={v => onChange('watermarkPosition', v)} />
      <Choice label="Style" options={STYLES} value={settings.watermarkStyle} onChange={v => onChange('watermarkStyle', v)} />
      {style && <span className="field-hint">{style.hint}</span>}
      <Choice label="Size" options={SIZES} value={settings.watermarkSize} onChange={v => onChange('watermarkSize', v)} />

      <div
        className={`watermark-preview is-${settings.watermarkPosition} is-${settings.watermarkStyle} is-${settings.watermarkSize}`}
        aria-label="Watermark preview"
        role="img"
      >
        {parts.length > 0
          ? <span className="watermark-preview__text">{parts.join('  ·  ')}</span>
          : <span className="watermark-preview__off">No watermark</span>}
      </div>
    </div>
  );
}
