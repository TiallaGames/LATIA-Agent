export interface RuntimeComponentStatus {
  id: string; name: string; state: 'missing'|'downloading'|'verifying'|'ready'|'error';
  received: number; bytes: number; error?: string;
}
export interface RuntimeComponentsApi {
  status(): Promise<RuntimeComponentStatus[]>;
  install(id: string): Promise<RuntimeComponentStatus[]>;
  cancel(id: string): Promise<void>;
  onProgress(callback: (states: RuntimeComponentStatus[]) => void): () => void;
}
