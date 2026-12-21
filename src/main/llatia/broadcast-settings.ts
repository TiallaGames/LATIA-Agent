export async function readBroadcastSettings(_owner: string) { return { enabled: false, sourceId: "", sourceName: "", quality: 720, portrait: false, code: "" }; }
export async function saveBroadcastSettings(_owner: string, _patch: Record<string, unknown>) { return readBroadcastSettings(_owner); }
