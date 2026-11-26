import { createApp } from 'vue'
import PopupApp from './PopupApp.vue'
import '@/assets/tailwind.css'

// Mounts the popup Vue application into popup/index.html.
createApp(PopupApp).mount('#app')
