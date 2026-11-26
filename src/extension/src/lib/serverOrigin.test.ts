import { describe, expect, it } from 'vitest'
import { parseServerOrigin } from './serverOrigin'

describe('parseServerOrigin', () => {
  it('reduces an HTTPS address to its origin and asks for that host and port only', () => {
    expect(parseServerOrigin(' https://Violet.Example.NET:8443/ ', false)).toEqual({
      ok: true,
      server: {
        origin: 'https://violet.example.net:8443',
        permissionPattern: 'https://violet.example.net:8443/*',
      },
    })
  })

  it('treats a bare host as HTTPS and drops the default port', () => {
    expect(parseServerOrigin('violet.example.net:443', false)).toEqual({
      ok: true,
      server: {
        origin: 'https://violet.example.net',
        permissionPattern: 'https://violet.example.net/*',
      },
    })
  })

  it('asks Firefox for the host without a port, which its match patterns do not support', () => {
    const result = parseServerOrigin('https://violet.example.net:8443', true)

    expect(result).toMatchObject({
      ok: true,
      server: {
        origin: 'https://violet.example.net:8443',
        permissionPattern: 'https://violet.example.net/*',
      },
    })
  })

  it.each([
    ['http://violet.example.net', 'HTTPS'],
    ['https://owner:secret@violet.example.net', 'user name or password'],
    ['https://violet.example.net/library', 'without a path'],
    ['https://violet.example.net/?next=/pair', 'without a path'],
    ['https://violet.example.net/#code=abc', 'without a path'],
    ['', 'Enter the address'],
    ['https://', 'such as'],
  ])('refuses %j', (input, message) => {
    const result = parseServerOrigin(input, false)

    expect(result.ok).toBe(false)
    expect(result.ok ? '' : result.message).toContain(message)
  })
})
