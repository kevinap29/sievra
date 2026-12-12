(function () {
  const STORAGE_KEY = 'sievra_theme';

  function getSystemScheme() {
    try {
      return window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches
        ? 'dark'
        : 'light';
    } catch {
      return 'light';
    }
  }

  function getStoredTheme() {
    try {
      const value = window.localStorage.getItem(STORAGE_KEY);
      return value === 'dark' || value === 'light' ? value : null;
    } catch {
      return null;
    }
  }

  function applyTheme(resolvedTheme, metaValue) {
    const isDark = resolvedTheme === 'dark';
    document.documentElement.classList.toggle('dark', isDark);

    const meta = document.querySelector('meta[name="color-scheme"]');
    if (meta) {
      meta.setAttribute('content', metaValue || (isDark ? 'dark' : 'light'));
    }

    return resolvedTheme;
  }

  window.sievraUi = {
    initTheme: function () {
      const stored = getStoredTheme();
      const resolved = stored || getSystemScheme();
      return applyTheme(resolved, stored || 'light dark');
    },

    getTheme: function () {
      return document.documentElement.classList.contains('dark') ? 'dark' : 'light';
    },

    setTheme: function (theme) {
      const next = theme === 'dark' ? 'dark' : 'light';
      const system = getSystemScheme();
      try {
        if (next === system) {
          window.localStorage.removeItem(STORAGE_KEY);
        } else {
          window.localStorage.setItem(STORAGE_KEY, next);
        }
      } catch {
        // Ignore storage errors if blocked; theme still applies in-memory.
      }
      return applyTheme(next, next === system ? 'light dark' : next);
    },

    toggleTheme: function () {
      const current = this.getTheme();
      const next = current === 'dark' ? 'light' : 'dark';
      return this.setTheme(next);
    }
  };
})();
