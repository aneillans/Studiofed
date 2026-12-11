// Camera settings from the API's exif object as [label, value] rows, skipping anything not recorded.
export function exifRows(exif) {
  if (!exif) return [];
  return [
    ['Camera', camera(exif.cameraMake, exif.cameraModel)],
    ['Lens', exif.lens],
    ['Focal length', exif.focalLengthMm && `${trim(exif.focalLengthMm)} mm`],
    ['Aperture', exif.fNumber && `f/${trim(exif.fNumber)}`],
    ['Shutter', exif.exposureSeconds && shutter(exif.exposureSeconds)],
    ['ISO', exif.iso && String(exif.iso)],
    ['Taken', exif.takenAt && taken(exif.takenAt)],
  ].filter(([, value]) => value);
}

// Makers often repeat their name in the model ("NIKON CORPORATION" / "NIKON Z 6_2"); show it once.
function camera(make, model) {
  if (!model) return make || '';
  const brand = (make || '').split(/\s+/)[0];
  return !brand || model.toLowerCase().startsWith(brand.toLowerCase()) ? model : `${brand} ${model}`;
}

function trim(value) {
  return Number(value.toFixed(1)).toString();
}

function shutter(seconds) {
  return seconds >= 1 ? `${trim(seconds)} s` : `1/${Math.round(1 / seconds)} s`;
}

// EXIF has no time zone, so the API sends the camera's local time without an offset. Parsing it as local time
// and printing it without conversion shows exactly what the camera recorded.
function taken(value) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  return date.toLocaleString(undefined, { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' });
}
