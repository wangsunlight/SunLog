import { ref } from 'vue';

type SunLogTheme = 'light' | 'dark';

const STORAGE_KEY = 'sunlog-shadcn-theme';

function resolveInitialTheme(): SunLogTheme {
  if (typeof window === 'undefined') return 'light';
  try {
    const saved = window.localStorage.getItem(STORAGE_KEY);
    if (saved === 'dark' || saved === 'light') return saved;
  } catch {
    // Ignore SecurityError in sandboxed iframes / strict privacy mode
  }
  return 'light';
}

const theme = ref<SunLogTheme>(resolveInitialTheme());

function applyTheme(next: SunLogTheme) {
  theme.value = next;
  if (typeof document !== 'undefined') {
    document.documentElement.classList.toggle('dark', next === 'dark');
  }
  if (typeof window !== 'undefined') {
    try {
      window.localStorage.setItem(STORAGE_KEY, next);
    } catch {
      // Ignore storage quota or SecurityError
    }
  }
}

applyTheme(theme.value);

export function useTheme() {
  const toggleTheme = () => applyTheme(theme.value === 'light' ? 'dark' : 'light');
  return {
    theme,
    toggleTheme
  };
}
