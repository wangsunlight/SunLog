<script setup lang="ts">
import { reactive, ref } from 'vue';
import { Eye, EyeOff, Lock, Moon, Sun, User } from 'lucide-vue-next';
import { api, type UserProfile } from '@/api';
import { useTheme } from '@/composables/useTheme';
import UiButton from '@/components/ui/UiButton.vue';
import UiInput from '@/components/ui/UiInput.vue';

const emit = defineEmits<{
  (e: 'logged-in', payload: { user: UserProfile; usingDefaultPassword?: boolean }): void;
}>();

const { theme, toggleTheme } = useTheme();

const form = reactive({
  username: 'admin',
  password: ''
});
const showPwd = ref(false);
const loading = ref(false);
const errorMsg = ref('');

async function handleSubmit() {
  if (loading.value) return;
  errorMsg.value = '';
  if (!form.username.trim() || !form.password) {
    errorMsg.value = '请输入用户名与登录密码';
    return;
  }
  loading.value = true;
  try {
    const res = await api.login(form.username.trim(), form.password);
    emit('logged-in', { user: res.user, usingDefaultPassword: Boolean(res.usingDefaultPassword) });
  } catch (err) {
    errorMsg.value = err instanceof Error ? err.message : '登录失败，请检查用户名或密码';
  } finally {
    loading.value = false;
  }
}
</script>

<template>
  <div class="relative flex min-h-screen flex-col items-center justify-center bg-background px-4 py-10">
    <!-- Subtle linear dot grid backdrop -->
    <div
      class="pointer-events-none fixed inset-0 opacity-45 dark:opacity-25"
      style="background-image: radial-gradient(var(--border) 1px, transparent 1px); background-size: 24px 24px"
    />

    <!-- Top-right theme switcher -->
    <div class="fixed right-5 top-5 z-10">
      <UiButton
        variant="outline"
        size="icon"
        :title="theme === 'light' ? '切换为暗夜模式' : '切换为明亮模式'"
        :aria-label="theme === 'light' ? '切换为暗夜模式' : '切换为明亮模式'"
        @click="toggleTheme"
      >
        <Moon v-if="theme === 'light'" class="h-4 w-4" />
        <Sun v-else class="h-4 w-4" />
      </UiButton>
    </div>

    <div class="relative z-10 w-full max-w-[390px]">
      <div class="rounded-2xl border border-border bg-card p-8 shadow-xl shadow-black/[0.04] dark:shadow-black/40">
        <!-- Brand Header -->
        <div class="mb-7 text-center">
          <div class="mx-auto mb-3.5 flex h-11 w-11 items-center justify-center rounded-xl border border-primary/20 bg-primary/10">
            <svg viewBox="0 0 24 24" class="h-5 w-5" aria-hidden="true">
              <circle cx="12" cy="12" r="7" fill="none" stroke="var(--primary)" stroke-width="2.4" />
              <circle cx="12" cy="12" r="2.8" fill="#10b981" />
            </svg>
          </div>
          <h1 class="text-xl font-semibold tracking-tight text-foreground">登录 SunLog 控制台</h1>
          <p class="mt-1.5 text-xs text-muted-foreground">高性能分布式日志检索、异常聚合与 MCP 观测平台</p>
        </div>

        <!-- Error Alert -->
        <div
          v-if="errorMsg"
          role="alert"
          class="mb-4 rounded-lg border border-destructive/30 bg-destructive/10 px-3 py-2 text-xs text-destructive"
        >
          {{ errorMsg }}
        </div>

        <form class="space-y-4" @submit.prevent="handleSubmit">
          <div class="space-y-1.5">
            <label for="login-username" class="block text-xs font-medium text-foreground">用户名</label>
            <UiInput
              id="login-username"
              v-model="form.username"
              placeholder="请输入用户名"
              autocomplete="username"
              input-class="h-10"
            >
              <template #prefix><User class="h-3.5 w-3.5" /></template>
            </UiInput>
          </div>

          <div class="space-y-1.5">
            <label for="login-password" class="block text-xs font-medium text-foreground">密码</label>
            <UiInput
              id="login-password"
              v-model="form.password"
              :type="showPwd ? 'text' : 'password'"
              placeholder="请输入登录密码"
              autocomplete="current-password"
              input-class="h-10"
            >
              <template #prefix><Lock class="h-3.5 w-3.5" /></template>
              <template #suffix>
                <button
                  type="button"
                  class="text-muted-foreground hover:text-foreground"
                  :aria-label="showPwd ? '隐藏密码' : '显示密码'"
                  @click="showPwd = !showPwd"
                >
                  <EyeOff v-if="showPwd" class="h-3.5 w-3.5" />
                  <Eye v-else class="h-3.5 w-3.5" />
                </button>
              </template>
            </UiInput>
          </div>

          <UiButton type="submit" size="lg" :loading="loading" class="mt-1 w-full">
            登录控制台
          </UiButton>
        </form>
      </div>
    </div>
  </div>
</template>
