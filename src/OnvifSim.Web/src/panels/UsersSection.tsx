import { useId, useRef, useState } from 'react';
import type { User } from '../model';
import { Dialog } from './Dialog';
import { TextField } from './fields';

type DeviceKind = 'camera' | 'radar';

// A device's ONVIF and RTSP users, changed in a dialog so a row can be added, renamed or removed
// before any of it is written: the server takes the whole list at once and refuses duplicates, so the
// names are checked here and a refused change stays in the dialog rather than turning into a global
// error. Cameras and radars share the same rules, so they share the same component.
export function Users({ subject, users, onChange }: { subject: DeviceKind; users: User[]; onChange: (users: User[]) => void }) {
  const [open, setOpen] = useState(false);
  return (
    <>
      {users.length === 0 ? (
        <p className="muted">No users: the {subject} asks for no credentials.</p>
      ) : (
        <p className="muted">Users: {users.map((user) => user.username).join(', ')}</p>
      )}
      <button type="button" aria-haspopup="dialog" onClick={() => setOpen(true)}>
        Manage users…
      </button>
      {open && (
        <UsersDialog
          subject={subject}
          users={users}
          onSave={(next) => {
            onChange(next);
            setOpen(false);
          }}
          onClose={() => setOpen(false)}
        />
      )}
    </>
  );
}

interface UserDraft {
  key: number;
  username: string;
  password: string;
}

function UsersDialog({
  subject,
  users,
  onSave,
  onClose,
}: {
  subject: DeviceKind;
  users: User[];
  onSave: (users: User[]) => void;
  onClose: () => void;
}) {
  const nextKey = useRef(0);
  const formId = useId();
  const [draft, setDraft] = useState<UserDraft[]>(() =>
    users.map((user) => ({ key: nextKey.current++, username: user.username, password: user.password })),
  );
  const [error, setError] = useState<string | null>(null);

  const update = (key: number, patch: Partial<UserDraft>) =>
    setDraft((rows) => rows.map((row) => (row.key === key ? { ...row, ...patch } : row)));
  const remove = (key: number) => setDraft((rows) => rows.filter((row) => row.key !== key));

  function add() {
    setError(null);
    setDraft((rows) => {
      const taken = new Set(rows.map((row) => row.username.trim().toLowerCase()));
      let number = rows.length + 1;
      while (taken.has(`user${number}`)) number++;
      return [...rows, { key: nextKey.current++, username: `user${number}`, password: '' }];
    });
  }

  function save() {
    const next = draft.map((row) => ({ username: row.username.trim(), password: row.password }));
    if (next.some((user) => user.username.length === 0)) {
      setError('Every user needs a name.');
      return;
    }
    const seen = new Set<string>();
    for (const user of next) {
      const name = user.username.toLowerCase();
      if (seen.has(name)) {
        setError(`The user name '${user.username}' is used more than once.`);
        return;
      }
      seen.add(name);
    }
    onSave(next);
  }

  return (
    <Dialog
      open
      title={`${subject === 'camera' ? 'Camera' : 'Radar'} users`}
      onClose={onClose}
      actions={
        <>
          <button type="button" onClick={onClose}>
            Cancel
          </button>
          <button type="submit" form={formId}>
            Save users
          </button>
        </>
      }
    >
      <form
        id={formId}
        onSubmit={(event) => {
          event.preventDefault();
          save();
        }}
      >
        {draft.length === 0 && <p className="muted">No users: the {subject} asks for no credentials.</p>}
        {draft.map((row) => (
          <div className="user" key={row.key}>
            <TextField label="User" value={row.username} onChange={(username) => update(row.key, { username })} />
            <TextField label="Password" type="password" value={row.password} onChange={(password) => update(row.key, { password })} />
            <button type="button" onClick={() => remove(row.key)}>
              Remove user
            </button>
          </div>
        ))}
        <button type="button" onClick={add}>
          Add user
        </button>
        {error && (
          <p className="dialog-error" role="alert">
            {error}
          </p>
        )}
      </form>
    </Dialog>
  );
}
