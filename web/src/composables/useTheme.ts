import { ref } from 'vue';

export type SunLogTheme = 'dark' | 'light';

const STORAGE_KEY = 'sunlog-ui-theme';

function resolveInitialTheme(): SunLogTheme {
  if (typeof window === 'undefined') return 'dark';
  const saved = window.localStorage.getItem(STORAGE_KEY);
  if (saved === 'light' || saved === 'dark') return saved;
  return 'dark';
}

const theme = ref<SunLogTheme>(resolveInitialTheme());

function applyTheme(next: SunLogTheme) {
  theme.value = next;
  if (typeof document !== 'undefined') {
    document.documentElement.setAttribute('data-theme', next);
  }
  if (typeof window !== 'undefined') {
    window.localStorage.setItem(STORAGE_KEY, next);
  }
}

applyTheme(theme.value);

export function useTheme() {
  const toggleTheme = () => applyTheme(theme.value === 'dark' ? 'light' : 'dark');
  return {
    theme,
    setTheme: applyTheme,
    toggleTheme
  };
}
