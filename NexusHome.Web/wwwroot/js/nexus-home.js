// Runs before the first paint, so that the page never flashes in the wrong theme.
window.nexusHome = (() => {
  const systemIsDark = matchMedia('(prefers-color-scheme: dark)');
  let chosen = null;
  try { chosen = localStorage.getItem('theme'); } catch { /* storage is blocked */ }

  const apply = () => {
    document.documentElement.dataset.theme = chosen ?? (systemIsDark.matches ? 'dark' : 'light');
  };
  systemIsDark.addEventListener('change', apply);
  apply();

  // After the current update of the page, because the target may only just be appearing.
  const focus = selector => setTimeout(() => document.querySelector(selector)?.focus());

  return {
    theme: () => chosen ?? 'system',
    setTheme: theme => {
      chosen = theme === 'system' ? null : theme;
      try {
        if (chosen) localStorage.setItem('theme', chosen);
        else localStorage.removeItem('theme');
      } catch { /* the choice lasts until the page is closed */ }
      apply();
    },
    focusHeading: () => focus('h1'),
    focusForm: () => focus('main form input'),
    focusInvalid: () => focus('[aria-invalid=true]'),
    focusConfirm: () => focus('#confirm-delete')
  };
})();
