import { onBeforeUnmount, ref } from 'vue';
import { copyWithToast } from '@/lib/meta';

/**
 * Copies text with toast feedback and tracks a temporary copied key with safe timer cleanup.
 */
export function useCopyFeedback(durationMs = 1800) {
  const copiedKey = ref<string | null>(null);
  let timer: ReturnType<typeof setTimeout> | null = null;

  function clear() {
    if (timer !== null) {
      clearTimeout(timer);
      timer = null;
    }
  }

  async function copy(text: string, key: string, label: string): Promise<boolean> {
    const ok = await copyWithToast(text, label);
    if (ok) {
      clear();
      copiedKey.value = key;
      timer = setTimeout(() => {
        copiedKey.value = null;
        timer = null;
      }, durationMs);
    }
    return ok;
  }

  onBeforeUnmount(clear);

  return { copiedKey, copy };
}
