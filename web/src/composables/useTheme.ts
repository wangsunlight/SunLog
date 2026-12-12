import { ref } from 'vue';

export type SunLogTheme = 'light' | 'dark';

const STORAGE_KEY = 'sunlog-shadcn-theme';

function resolveInitialTheme(): SunLogTheme {
  if (typeof window === 'undefined') return 'light';
  const saved = window.localStorage.getItem(STORAGE_KEY);
  if (saved === 'dark' || saved === 'light') return saved;
  return 'light';
}

const theme = ref<SunLogTheme>(resolveInitialTheme());

function applyTheme(next: SunLogTheme) {
  theme.value = next;
  if (typeof document !== 'undefined') {
    const root = document.documentElement;
    root.setAttribute('data-theme', next);
    root.classList.toggle('dark', next === 'dark');
  }
  if (typeof window !== 'undefined') {
    window.localStorage.setItem(STORAGE_KEY, next);
  }
}

applyTheme(theme.value);

export function useTheme() {
  const toggleTheme = () => applyTheme(theme.value === 'light' ? 'dark' : 'light');
  return {
    theme,
    setTheme: applyTheme,
    toggleTheme
  };
}
