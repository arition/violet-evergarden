<script setup lang="ts">
import { MotionConfig } from 'motion-v'
import { RouterView } from 'vue-router'
</script>

<template>
  <!-- With reduced-motion="user", motion components skip transform animation when the OS asks for reduced motion and keep the opacity fade. -->
  <MotionConfig reduced-motion="user">
    <RouterView />
  </MotionConfig>
</template>
