import { Logger } from '@nestjs/common';
import { createTestApp, TestContext } from '../../test/context';
import { UsernameCaseCheck } from './username-case-check';

describe('users whose names differ in case only (from an older version)', () => {
  let ctx: TestContext;
  let warn: jest.SpyInstance;
  beforeEach(async () => {
    ctx = await createTestApp();
    warn = jest.spyOn(Logger.prototype, 'warn').mockImplementation(() => undefined);
  });
  afterEach(async () => {
    warn.mockRestore();
    await ctx.prisma.user.deleteMany();
    await ctx.prisma.$executeRawUnsafe('CREATE UNIQUE INDEX IF NOT EXISTS "User_username_lower_key" ON "User" (LOWER("username"))');
    await ctx.close();
  });
  const names = async (...list: string[]) => { for (const username of list) await ctx.prisma.user.create({ data: { username, displayName: username } }); };

  it('are named in the server log at every start', async () => {
    await ctx.prisma.$executeRawUnsafe('DROP INDEX "User_username_lower_key"');
    await names('bob', 'Bob', 'anna');
    await ctx.app.get(UsernameCaseCheck).onApplicationBootstrap();
    expect(warn).toHaveBeenCalledTimes(1);
    expect(warn.mock.calls[0][0]).toMatch(/\b(bob, Bob|Bob, bob)\b/);
    expect(warn.mock.calls[0][0]).not.toContain('anna');
  });

  it('nothing is logged without such users', async () => {
    await names('bob', 'anna');
    await ctx.app.get(UsernameCaseCheck).onApplicationBootstrap();
    expect(warn).not.toHaveBeenCalled();
  });
});
