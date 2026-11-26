import { createApp } from 'vue'
import App from '@/App.vue'
import { takePairingCodeFromAddressBar } from '@/lib/pairingLink'
import { createAppRouter } from '@/router'
import '@/style.css'

// Runs before the router or any request, so a pairing code never stays in the address bar.
takePairingCodeFromAddressBar(window.location, window.history)

createApp(App).use(createAppRouter()).mount('#app')
