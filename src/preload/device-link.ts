export type ClientDevice = {
  id: string;
  name: string;
  type: "pc" | "phone";
  platform?: string;
};
export function createDeviceLinkPreload() {
  return {};
}
