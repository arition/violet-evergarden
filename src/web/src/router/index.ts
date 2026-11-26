import type { Router, RouterHistory } from 'vue-router'
import { createRouter, createWebHistory } from 'vue-router'
import {
  hasPairingLinkParameters,
  pairingPath,
  readPairingLinkCode,
  rememberPairingLinkCode,
} from '@/lib/pairingLink'
import { forgetWorkspaceSearch } from '@/composables/useWorkspaceSearch'
import { rememberLibraryPath } from '@/lib/libraryView'
import { hasOwnerSession } from '@/lib/ownerSession'
import HomeView from '@/views/HomeView.vue'
import LoginView from '@/views/LoginView.vue'
import PairView from '@/views/PairView.vue'
import SecurityView from '@/views/SecurityView.vue'
import SetupView from '@/views/SetupView.vue'

/**
 * Who may open a route. `owner` routes need a live session, and `guest` routes send a
 * signed-in owner home.
 */
type RouteAccess = 'owner' | 'guest'

declare module 'vue-router' {
  interface RouteMeta {
    access: RouteAccess
    /** Text placed before the app name in the document title. */
    title: string
  }
}

/** Builds the app router. Tests pass a memory history instead of the browser's. */
export function createAppRouter(history: RouterHistory = createWebHistory()): Router {
  const router = createRouter({
    history,
    routes: [
      { path: '/', name: 'home', component: HomeView, meta: { access: 'owner', title: 'Home' } },
      {
        // Only a hyphenated UUID matches, so any other path falls through to home.
        path: '/items/:id([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})',
        name: 'item',
        // Loaded on first visit, so the Markdown parser and viewers stay out of the main bundle.
        component: () => import('@/views/ItemView.vue'),
        meta: { access: 'owner', title: 'Item' },
      },
      {
        path: '/save',
        name: 'save',
        component: () => import('@/views/DirectSaveView.vue'),
        meta: { access: 'owner', title: 'Save to Vault' },
      },
      {
        path: '/settings',
        name: 'settings',
        component: () => import('@/views/SettingsView.vue'),
        meta: { access: 'owner', title: 'Settings' },
      },
      {
        path: '/login',
        name: 'login',
        component: LoginView,
        meta: { access: 'guest', title: 'Sign in' },
      },
      {
        path: '/setup',
        name: 'setup',
        component: SetupView,
        meta: { access: 'guest', title: 'First-run setup' },
      },
      {
        path: pairingPath,
        name: 'pair',
        component: PairView,
        meta: { access: 'owner', title: 'Approve extension' },
      },
      {
        path: '/security',
        name: 'security',
        component: SecurityView,
        meta: { access: 'owner', title: 'Sign-in security' },
      },
      { path: '/:unknownPath(.*)*', redirect: '/' },
    ],
  })

  router.beforeEach(async (to) => {
    // Handle a pairing code before any session request so it never reaches the server.
    if (to.name === 'pair') {
      const search = new URL(to.fullPath, window.location.origin).search
      if (hasPairingLinkParameters(search, to.hash)) {
        rememberPairingLinkCode(readPairingLinkCode(search, to.hash))
        return { name: 'pair', replace: true }
      }
    }
    const isSignedIn = await hasOwnerSession()
    if (to.meta.access === 'owner' && !isSignedIn) {
      return { name: 'login', query: to.name === 'home' ? {} : { next: to.path }, replace: true }
    }
    if (to.meta.access === 'guest' && isSignedIn) {
      return { name: 'home', replace: true }
    }
  })

  router.afterEach((to, from, failure) => {
    if (failure) {
      return
    }
    // Arriving at sign-in or setup means the session is over, so the last search is dropped too.
    if (to.meta.access === 'guest') {
      forgetWorkspaceSearch()
    }
    if (to.name === 'home') {
      rememberLibraryPath(to.fullPath)
    }
    document.title = `${to.meta.title} · Violet Evergarden`
    // After an in-app navigation to another screen, start keyboard and screen reader users at
    // the new heading. A query change on the same screen, such as a library filter, keeps focus.
    if (from.matched.length > 0 && to.path !== from.path) {
      requestAnimationFrame(() => document.querySelector<HTMLElement>('main h1')?.focus())
    }
  })

  return router
}

/**
 * Turns a `next` query value from the sign-in screen into a path inside this app. Anything
 * that is not a known owner route falls back to home, so the value cannot redirect elsewhere.
 */
export function resolveReturnPath(router: Router, next: unknown): string {
  if (typeof next !== 'string' || !next.startsWith('/') || next.startsWith('//')) {
    return '/'
  }
  const target = router.resolve(next)
  return target.name !== undefined && target.meta.access === 'owner' ? target.path : '/'
}
