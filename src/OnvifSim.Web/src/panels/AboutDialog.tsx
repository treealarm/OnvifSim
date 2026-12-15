import { useState } from 'react';
import { api, type BuildInfo } from '../api';
import { Dialog } from './Dialog';

// The version, commit and build time of the server this editor is talking to. Read when the dialog is
// first opened; the answer does not change while the page is live.
export function AboutDialog() {
  const [open, setOpen] = useState(false);
  const [info, setInfo] = useState<BuildInfo | null>(null);
  const [error, setError] = useState<string | null>(null);

  function show() {
    setOpen(true);
    setError(null);
    api.about().then(setInfo, (failure: unknown) => {
      setError(failure instanceof Error ? failure.message : String(failure));
    });
  }

  return (
    <>
      <button type="button" aria-haspopup="dialog" onClick={show}>
        About
      </button>
      <Dialog
        open={open}
        title="About OnvifSim"
        onClose={() => setOpen(false)}
        actions={
          <button type="button" onClick={() => setOpen(false)}>
            Close
          </button>
        }
      >
        {error ? (
          <p className="dialog-error" role="alert">
            {error}
          </p>
        ) : !info ? (
          <p className="muted">Reading the version…</p>
        ) : (
          <dl className="about">
            <dt>Version</dt>
            <dd>{info.version}</dd>
            <dt>Build</dt>
            <dd title={info.revision || undefined}>{info.revision ? info.revision.slice(0, 7) : 'unknown'}</dd>
            <dt>Built</dt>
            <dd title={info.builtAt || undefined}>{builtLabel(info.builtAt)}</dd>
          </dl>
        )}
      </Dialog>
    </>
  );
}

function builtLabel(builtAt: string): string {
  if (!builtAt) return 'unknown';
  const date = new Date(builtAt);
  return Number.isNaN(date.getTime()) ? builtAt : date.toLocaleString();
}
