import { startSpritePet } from './pet/sprite-pet';
import './ui/theme';
const canvas = document.getElementById('latia-pet-canvas') as HTMLCanvasElement;
let dispose: (() => void) | undefined;
let closing = false;
void startSpritePet(canvas).then(stop => { if (closing) stop(); else dispose = stop; }).catch(error => {
  document.body.dataset.petState = 'failed';
  console.error('[LATIA] Desktop pet could not start:', error);
});
window.addEventListener('beforeunload', () => { closing = true; dispose?.(); });
