import { CircleAlert, RotateCw } from 'lucide-react';
import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { useRouteError } from 'react-router';
import { Button } from '@/components/ui/button';

/** Error element of the root routes: shown instead of a blank page when rendering or loading a page throws. */
export function CrashScreen() {
  const { t } = useTranslation();
  const error = useRouteError();
  useEffect(() => { console.error(error); }, [error]);
  return (
    <main className="flex min-h-dvh items-center justify-center bg-canvas px-4">
      <div className="w-full max-w-sm" role="alert">
        <CircleAlert className="size-6 text-muted-foreground" aria-hidden="true" />
        <h1 className="mt-5 text-xl font-semibold">{t('common.crashTitle')}</h1>
        <p className="mt-2 text-base text-muted-foreground">{t('common.crashBody')}</p>
        <Button className="mt-6" onClick={() => window.location.reload()}>
          <RotateCw />
          {t('common.reload')}
        </Button>
      </div>
    </main>
  );
}
