import { constants } from "node:fs";
import { open, readlink } from "node:fs/promises";
import { resolve } from "node:path";
// Resolve the opened descriptor, read only its original length, then verify the same snapshot.
export async function readSnapshot(file: string, maximum: number): Promise<Buffer> {
  if (process.platform !== "linux") throw new Error("Cannot verify the selected file.");
  const path = resolve(file);
  const handle = await open(path, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
  let bytes: Buffer;
  try {
    const descriptor = "/proc/self/fd/" + handle.fd;
    const before = await handle.stat({ bigint: true });
    if (!before.isFile() || before.nlink !== 1n || before.size > BigInt(maximum)
        || await readlink(descriptor) !== path) throw new Error("Cannot verify the selected file.");
    bytes = Buffer.alloc(Number(before.size));
    const result = await handle.read(bytes, 0, bytes.length, 0);
    const after = await handle.stat({ bigint: true });
    if (result.bytesRead !== bytes.length || after.ctimeNs !== before.ctimeNs ||
        after.nlink !== 1n || await readlink(descriptor) !== path) throw new Error("Cannot verify the selected file.");
  } finally {
    await handle.close();
  }
  return bytes;
}
