import type { ExtensionContext } from "vscode";
import { API_CREDENTIALS_SECRET_KEY } from "@/shared/constants";
import { getApiOrigin } from "@/shared/security/ApiOrigin";
import { backendCredential } from "./BackendCredentialImport";

// Only credentials already associated with a provider origin can be transferred automatically.
// Keep the original SecretStorage data until migration can be verified independently.
export async function syncRuntimeCredentials(context: ExtensionContext): Promise<void> {
  const raw = await context.secrets.get(API_CREDENTIALS_SECRET_KEY);
  if (!raw) return;
  const stored = JSON.parse(raw);
  if (stored?.version !== 2 || !stored.byOrigin || typeof stored.byOrigin !== "object") return;
  for (const [origin, value] of Object.entries(stored.byOrigin)) {
    if (typeof value !== "string" || !value || getApiOrigin(origin) !== origin) continue;
    const marker = "backendCredentialImported:" + origin;
    if (context.globalState.get<boolean>(marker)) continue;
    const result = await backendCredential(context, "import", origin, value);
    if (!result.available) throw new Error("Local credential service unavailable.");
    await context.globalState.update(marker, true);
  }
}
