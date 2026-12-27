import { createTestApp, type TestContext } from '../test/context';
import { httpAdapter } from './bootstrap';

describe('HTTP adapter', () => {
  let ctx: TestContext;
  beforeAll(async () => { ctx = await createTestApp(); });
  afterAll(async () => { await ctx.close(); });

  it('accepts JSON bodies up to 10 MiB, in the tests as in production', async () => {
    const login = (bytes: number) => ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'x'.repeat(bytes), password: 'y' } });
    expect((await login(2 * 1024 * 1024)).statusCode).not.toBe(413);
    expect((await login(10 * 1024 * 1024)).statusCode).toBe(413);
  });
  it('takes the client address behind an appending proxy, not what the client claimed', async () => {
    const ipOf = async (trustProxy: boolean | string[], remoteAddress: string) => {
      const fastify = httpAdapter({ trustProxy }).getInstance();
      fastify.get('/ip', async (req) => req.ip);
      const res = await fastify.inject({ url: '/ip', remoteAddress, headers: { 'x-forwarded-for': '203.0.113.66, 198.51.100.7' } });
      await fastify.close();
      return res.body;
    };
    expect(await ipOf(['10.0.0.1/32'], '10.0.0.1')).toBe('198.51.100.7');
    expect(await ipOf(['10.0.0.1/32', '198.51.100.7/32'], '10.0.0.1')).toBe('203.0.113.66'); // two known proxies
    expect(await ipOf(['10.0.0.1/32'], '192.0.2.9')).toBe('192.0.2.9'); // not a proxy: the header is ignored
    expect(await ipOf(true, '10.0.0.1')).toBe('203.0.113.66'); // for a proxy that replaces the header (Caddy)
  });
});
