import { computed, ref, type Ref } from 'vue';
import { api } from '@/api';

/**
 * Shared environment list loader with request sequence guard and automatic stale-filter reset.
 */
export function useEnvironments(
  getProjectId: () => string,
  environmentFilter: Ref<string>,
  allLabel = '全部环境'
) {
  const environments = ref<string[]>([]);
  let seq = 0;

  const environmentOptions = computed(() => [
    { label: allLabel, value: '' },
    ...environments.value.map((env) => ({ label: env, value: env }))
  ]);

  async function loadEnvironments(): Promise<boolean> {
    const mySeq = ++seq;
    let resetFilter = false;
    try {
      const list = await api.getEnvironments(getProjectId() || undefined);
      if (mySeq !== seq) return false;
      environments.value = list;
      if (environmentFilter.value && !list.includes(environmentFilter.value)) {
        environmentFilter.value = '';
        resetFilter = true;
      }
    } catch {
      if (mySeq !== seq) return false;
      environments.value = [];
    }
    return resetFilter;
  }

  return {
    environments,
    environmentOptions,
    loadEnvironments
  };
}
