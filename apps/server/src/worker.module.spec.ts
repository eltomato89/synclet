import { Test } from '@nestjs/testing';
import { createTestApp, createTestUser, createTestSpace } from '../test/context';
import { loadConfig } from './config';
import { WorkerModule } from './worker.module';
import { WorkerRunner } from './worker/worker-runner';

describe('WorkerModule', () => {
  it('compiles and the runner resolves after stop()', async () => {
    const ctx = await createTestApp(); // empty database, temporary roots
    try {
      const config = { ...ctx.config, role: 'worker' as const };
      const app = await (await Test.createTestingModule({ imports: [WorkerModule.forRoot(config)] }).compile()).init();
      const runner = app.get(WorkerRunner);
      let done = false;
      const running = runner.run().then(() => { done = true; });
      await new Promise((r) => setTimeout(r, 20));
      expect(done).toBe(false);
      runner.stop();
      await running;
      expect(done).toBe(true);
      await app.close();
    } finally {
      await ctx.close();
    }
  });

  it('never writes the space roots: they belong to the server, whose data root may differ', async () => {
    const ctx = await createTestApp();
    try {
      await createTestUser(ctx, 'alice');
      await createTestSpace(ctx, 'Familie');
      const roots = () => ctx.prisma.space.findMany({ select: { id: true, rootPath: true, status: true }, orderBy: { id: 'asc' } });
      const before = await roots();
      const config = { ...loadConfig({}), dataRoot: '/other/data', teamsRoot: '/other/teams', role: 'worker' as const };
      const app = await (await Test.createTestingModule({ imports: [WorkerModule.forRoot(config)] }).compile()).init();
      await app.close();
      expect(await roots()).toEqual(before);
    } finally {
      await ctx.close();
    }
  });
});
