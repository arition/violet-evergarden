/// <reference lib="dom" />
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { crc32, deflateSync } from 'node:zlib'
import type { Page } from '@playwright/test'

/** The backend's local enrichment fixtures, which its OCR and SigLIP tests already rank. */
const backendFixtureDirectory = join(
  import.meta.dirname,
  '../../backend/Violet.Tests/Fixtures/LocalEnrichment',
)

/**
 * Reads one of the backend's fixture rasters: `apple.png` and `car.png` are photos SigLIP tells
 * apart by description, and `catalogue.png` carries the OCR text "summer catalogue".
 */
export function backendFixture(name: 'apple.png' | 'car.png' | 'catalogue.png'): Buffer {
  return readFileSync(join(backendFixtureDirectory, name))
}

/** Writes one PNG chunk: length, type, data and CRC. */
function pngChunk(type: string, data: Buffer): Buffer {
  const length = Buffer.alloc(4)
  length.writeUInt32BE(data.length)
  const typeAndData = Buffer.concat([Buffer.from(type, 'ascii'), data])
  const checksum = Buffer.alloc(4)
  checksum.writeUInt32BE(crc32(typeAndData))
  return Buffer.concat([length, typeAndData, checksum])
}

/**
 * Encodes an opaque 8-bit RGB PNG from a color function. The passive capture tests need images
 * of at least 300x300 pixels, which the backend fixtures are not.
 */
export function encodePng(
  width: number,
  height: number,
  color: (x: number, y: number) => [number, number, number],
): Buffer {
  const header = Buffer.alloc(13)
  header.writeUInt32BE(width, 0)
  header.writeUInt32BE(height, 4)
  header[8] = 8 // bit depth
  header[9] = 2 // truecolor
  const rows = Buffer.alloc((width * 3 + 1) * height)
  for (let y = 0; y < height; y++) {
    const rowStart = y * (width * 3 + 1)
    // Filter type 0 (none) starts each scanline.
    rows[rowStart] = 0
    for (let x = 0; x < width; x++) {
      const [red, green, blue] = color(x, y)
      rows.set([red, green, blue], rowStart + 1 + x * 3)
    }
  }
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    pngChunk('IHDR', header),
    pngChunk('IDAT', deflateSync(rows)),
    pngChunk('IEND', Buffer.alloc(0)),
  ])
}

/**
 * A smooth two-color pattern with a bright disc, distinct per `hue` (0 to 255). A non-zero `seed`
 * (a 32-bit integer) is drawn as a strip of 32 black and white blocks along the top edge, so
 * photos with different seeds never share bytes, which keeps a capture new to the server.
 */
export function syntheticPhoto(width: number, height: number, hue: number, seed = 0): Buffer {
  return encodePng(width, height, (x, y) => {
    if (seed !== 0 && y < 8) {
      const bit = Math.floor((x * 32) / width)
      return (seed >>> bit) & 1 ? [255, 255, 255] : [0, 0, 0]
    }
    const dx = x - width * 0.6
    const dy = y - height * 0.4
    const inDisc = dx * dx + dy * dy < (Math.min(width, height) * 0.2) ** 2
    if (inDisc) {
      return [250, 240, 200]
    }
    return [
      Math.round((hue + (x * 120) / width) % 256),
      Math.round((y * 200) / height),
      Math.round(255 - hue / 2),
    ]
  })
}

/** Re-encodes a PNG image as JPEG in the browser's OffscreenCanvas. */
export async function reencodePngAsJpeg(page: Page, png: Buffer, quality = 0.8): Promise<Buffer> {
  if (page.url() === 'about:blank') {
    await page.goto('/')
  }
  const encoded = await page.evaluate(
    async ({ data, jpegQuality }) => {
      const bitmap = await createImageBitmap(
        new Blob([new Uint8Array(data)], { type: 'image/png' }),
      )
      const canvas = new OffscreenCanvas(bitmap.width, bitmap.height)
      canvas.getContext('2d')!.drawImage(bitmap, 0, 0)
      const blob = await canvas.convertToBlob({ type: 'image/jpeg', quality: jpegQuality })
      return [...new Uint8Array(await blob.arrayBuffer())]
    },
    { data: [...png], jpegQuality: quality },
  )
  return Buffer.from(encoded)
}
