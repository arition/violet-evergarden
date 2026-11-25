import { createApp } from 'vue'
import PopupApp from './PopupApp.vue'
import './style.css'

// Mounts the popup Vue application into popup/index.html.
createApp(PopupApp).mount('#app')
