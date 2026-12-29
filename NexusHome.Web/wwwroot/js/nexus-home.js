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

  // When a control goes away after its use, browsers send the keyboard focus back to the start of
  // the document. The heading of the page is a better place to go on from.
  let focused = null;
  addEventListener('focusin', event => { focused = event.target; });
  addEventListener('focusout', event => setTimeout(() => {
    if (event.target === focused && focused.isConnected && document.activeElement !== focused) focused = null;
  }));
  new MutationObserver(() => {
    const heading = document.querySelector('h1');
    if (focused && !focused.isConnected && heading && document.activeElement === document.body) {
      heading.focus({ preventScroll: true });
    }
  }).observe(document, { childList: true, subtree: true });

  const tabs = new BroadcastChannel('nexushome');

  return {
    // Signing in, refreshing and signing out all change the refresh cookie, which works once. So
    // they take turns, across tabs too.
    // ponytail: browsers have no locks on a plain HTTP address other than localhost. There, two tabs
    // that refresh at the same moment end the sign-in. HTTPS solves it.
    sendInTurn: (address, body) => {
      const send = async () => {
        try {
          const response = await fetch(address, {
            method: 'POST',
            headers: body ? { 'Content-Type': 'application/json' } : {},
            body: body ? JSON.stringify(body) : null,
            signal: AbortSignal.timeout(20000)
          });
          return { status: response.status, body: await response.text() };
        } catch {
          return { status: 0, body: '' };
        }
      };
      return navigator.locks ? navigator.locks.request('nexushome-session', send) : send();
    },
    // The user who signed in or changed the password here, or null after a sign-out.
    tellTabs: userName => tabs.postMessage(userName),
    listenToTabs: session => { tabs.onmessage = message => session.invokeMethodAsync('ChangedInAnotherTab', message.data); },
    theme: () => chosen ?? 'system',
    setTheme: theme => {
      chosen = theme === 'system' ? null : theme;
      try {
        if (chosen) localStorage.setItem('theme', chosen);
        else localStorage.removeItem('theme');
      } catch { /* the choice lasts until the page is closed */ }
      apply();
    },
    money: (amount, currency, exact) => {
      const format = new Intl.NumberFormat(navigator.language, { style: 'currency', currency, ...(exact && { maximumFractionDigits: 20 }) });
      const text = format.format(amount);
      // What rounds to nothing still costs something.
      return amount > 0 && text === format.format(0)
        ? `less than ${format.format(10 ** -format.resolvedOptions().maximumFractionDigits)}`
        : text;
    },
    copy: async element => {
      try {
        await navigator.clipboard.writeText(element.textContent);
        return true;
      } catch {
        getSelection().selectAllChildren(element);
        return false;
      }
    },
    // After the current update of the page, because the target may only just be appearing.
    focus: selector => { setTimeout(() => document.querySelector(selector)?.focus()); }
  };
})();
