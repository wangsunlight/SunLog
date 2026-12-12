import { ref } from 'vue';

export interface ToastItem {
  id: number;
  type: 'success' | 'error' | 'info';
  message: string;
}

const toasts = ref<ToastItem[]>([]);
let seed = 1;

export function useToast() {
  const push = (message: string, type: ToastItem['type'] = 'info', duration = 3000) => {
    const id = seed++;
    toasts.value.push({ id, type, message });
    setTimeout(() => {
      toasts.value = toasts.value.filter((t) => t.id !== id);
    }, duration);
  };

  return {
    toasts,
    success: (m: string) => push(m, 'success'),
    error: (m: string) => push(m, 'error', 4200),
    info: (m: string) => push(m, 'info')
  };
}
