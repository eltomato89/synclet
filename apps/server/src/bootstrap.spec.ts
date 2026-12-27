import { createTestApp, type TestContext } from '../test/context';

describe('HTTP adapter', () => {
  let ctx: TestContext;
  beforeAll(async () => { ctx = await createTestApp(); });
  afterAll(async () => { await ctx.close(); });

  it('accepts JSON bodies up to 10 MiB, in the tests as in production', async () => {
    const login = (bytes: number) => ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'x'.repeat(bytes), password: 'y' } });
    expect((await login(2 * 1024 * 1024)).statusCode).not.toBe(413);
    expect((await login(10 * 1024 * 1024)).statusCode).toBe(413);
  });
});
