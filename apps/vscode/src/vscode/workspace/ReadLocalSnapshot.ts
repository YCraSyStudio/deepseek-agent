import type { Uri } from "vscode";
import { readSnapshot } from "@/infrastructure/persistence/ReadSnapshot";

export async function readLocalSnapshot(uri: Uri, maximum: number): Promise<Buffer> {
  if (uri.scheme !== "file") throw new Error("Expected a local file.");
  return readSnapshot(uri.fsPath, maximum);
}
