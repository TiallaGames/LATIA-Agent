declare const __LATIA_GMAIL_CLIENT_ID__: string | undefined;
declare const __LATIA_GMAIL_CLIENT_SECRET__: string | undefined;

export function getGmailClientId(): string | null {
  if (typeof __LATIA_GMAIL_CLIENT_ID__ !== "string") return null;
  const clientId = __LATIA_GMAIL_CLIENT_ID__.trim();
  return clientId.length > 0 ? clientId : null;
}

export function getGmailClientSecret(): string | null {
  if (typeof __LATIA_GMAIL_CLIENT_SECRET__ !== "string") return null;
  const clientSecret = __LATIA_GMAIL_CLIENT_SECRET__.trim();
  return clientSecret.length > 0 ? clientSecret : null;
}
