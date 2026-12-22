import { Alert, Button } from "antd";

export function BroadcastPanel() {
  return (
    <section style={{ display: "grid", gap: 12 }}>
      <Alert
        type="info"
        message="Device Screen Sharing (Official Edition)"
        description="Cross-device screen sharing and remote control are included in LATIA Agent Official Edition."
      />
      <Button type="primary" href="https://tialla.org/latia-agent" target="_blank" rel="noreferrer">
        Download Official Edition
      </Button>
    </section>
  );
}
