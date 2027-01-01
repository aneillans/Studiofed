// The browser's storage, which can be blocked altogether (even looking at window.localStorage then throws) or full. What
// can't be saved is kept in memory, so it lasts until the page is closed. Everything that stores goes through here.

const memory = new Map();

export function getStored(key) {
  // Newer than whatever is saved under the same key, as it's only here when saving it failed.
  if (memory.has(key)) return memory.get(key);
  try {
    return window.localStorage.getItem(key);
  } catch {
    return null;
  }
}

export function setStored(key, value) {
  try {
    window.localStorage.setItem(key, value);
    memory.delete(key);
  } catch {
    memory.set(key, String(value));
  }
}

export function removeStored(key) {
  memory.delete(key);
  try {
    window.localStorage.removeItem(key);
  } catch {
    // Blocked, so there's nothing saved to remove.
  }
}

// Whether this is the first call for the key in this tab, which lasts through reloads, until clearOnce. Never with
// storage blocked, as the next call couldn't tell.
export function once(key) {
  try {
    if (window.sessionStorage.getItem(key)) return false;
    window.sessionStorage.setItem(key, '1');
    return true;
  } catch {
    return false;
  }
}

export function clearOnce(key) {
  try {
    window.sessionStorage.removeItem(key);
  } catch {
    // Blocked, so nothing was saved.
  }
}
