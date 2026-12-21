import { Alert, Button } from "antd";

export function BroadcastPanel() {
  return (
    <section style={{ display: "grid", gap: 12 }}>
      <Alert
        type="info"
        message="OBS Broadcast Relay (Official Edition)"
        description="Cross-account encrypted OBS program audio/video relay is included in LATIA Agent Official Edition."
      />
      <Button type="primary" href="https://tialla.org/latia-agent" target="_blank" rel="noreferrer">
        Download Official Edition
      </Button>
    </section>
  );
}
