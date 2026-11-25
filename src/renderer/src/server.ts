import { createSnapshotServer } from './snapshot-server.js'

// Only the private Compose network needs the listener off loopback.
const host = process.env.RENDERER_HOST ?? '127.0.0.1'
const port = Number(process.env.RENDERER_PORT ?? '3000')
if (!Number.isInteger(port) || port < 1 || port > 65535)
  throw new Error('RENDERER_PORT must be a TCP port')
createSnapshotServer().listen(port, host)
