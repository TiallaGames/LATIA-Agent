import { expect, it } from 'vitest';
import { deviceError } from './device-error';
it('explains a remote locked-file failure without exposing paths or internal RPC names',()=>{
 const message=deviceError(new Error("Error invoking remote method 'rpc': EBUSY open C:\\private\\agent.env"),'fallback');
 expect(message).toContain('更新客户端');expect(message).not.toContain('private');
 expect(deviceError(new Error('Unknown failure with private content'),'fallback')).toBe('fallback');
 expect(deviceError(new Error('Error: 未安装 ShadowDesk'),'fallback')).toBe('未安装 ShadowDesk');
});
