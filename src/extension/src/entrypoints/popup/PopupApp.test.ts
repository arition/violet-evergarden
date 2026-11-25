import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import PopupApp from './PopupApp.vue'

describe('PopupApp', () => {
  it('renders the extension title and purpose copy', () => {
    const wrapper = mount(PopupApp)

    expect(wrapper.get('h1').text()).toBe('Violet Evergarden')
    expect(wrapper.text()).toContain(
      'Save the webpages and images you browse to your self-hosted memory.',
    )
  })
})
