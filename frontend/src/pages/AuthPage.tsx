import { useState, type FormEvent } from 'react';
import { Lock, Server } from 'lucide-react';
import { api, type AuthStatus } from '../api/client';

interface AuthPageProps {
  configured: boolean;
  onAuthenticated: (next: AuthStatus) => void;
}

export function AuthPage({ configured, onAuthenticated }: AuthPageProps) {
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);

    if (!configured) {
      if (password.length < 6) {
        setError('Password must be at least 6 characters.');
        return;
      }
      if (password !== confirmPassword) {
        setError('Passwords do not match.');
        return;
      }
    } else if (!password) {
      setError('Enter the administrator password.');
      return;
    }

    setSubmitting(true);
    try {
      const result = configured
        ? await api.login(password)
        : await api.setupPassword(password);
      onAuthenticated(result);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Authentication failed.');
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div className="flex min-h-screen items-center justify-center bg-[#1e1e1e] px-4 text-[#cccccc]">
      <div className="w-full max-w-sm rounded border border-[#2b2b2b] bg-[#181818] p-6">
        <div className="flex items-center gap-2.5 border-b border-[#2b2b2b] pb-4">
          <div className="flex h-7 w-7 items-center justify-center rounded bg-[var(--accent)] text-[var(--accent-fg)]">
            <Server className="h-4 w-4" />
          </div>
          <div>
            <div className="text-sm font-semibold text-white">Mendako</div>
            <div className="text-[11px] text-zinc-400">
              {configured ? 'Administrator Sign In' : 'Initial Administrator Setup'}
            </div>
          </div>
        </div>

        <form onSubmit={(e) => void handleSubmit(e)} className="mt-5 space-y-4">
          <p className="text-xs text-zinc-400">
            {configured
              ? 'Enter the administrator password to access the control panel.'
              : 'Create an administrator password to protect the web panel. DoH remains publicly accessible.'}
          </p>

          <div>
            <label className="block text-xs font-medium text-zinc-200">
              {configured ? 'Password' : 'New administrator password'}
            </label>
            <div className="relative mt-1.5">
              <Lock className="pointer-events-none absolute left-3 top-2.5 h-3.5 w-3.5 text-zinc-500" />
              <input
                type="password"
                autoFocus
                autoComplete={configured ? 'current-password' : 'new-password'}
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                placeholder={configured ? 'Enter password' : 'At least 6 characters'}
                className="w-full rounded border border-[#363636] bg-[#1e1e1e] py-2 pl-9 pr-3 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
          </div>

          {!configured && (
            <div>
              <label className="block text-xs font-medium text-zinc-200">
                Confirm password
              </label>
              <input
                type="password"
                autoComplete="new-password"
                value={confirmPassword}
                onChange={(e) => setConfirmPassword(e.target.value)}
                placeholder="Repeat password"
                className="mt-1.5 w-full rounded border border-[#363636] bg-[#1e1e1e] px-3 py-2 text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
          )}

          {error && <div className="text-xs text-red-400">{error}</div>}

          <button
            type="submit"
            disabled={submitting}
            className="w-full rounded bg-[var(--accent)] px-4 py-2 text-xs font-medium text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-50"
          >
            {submitting
              ? configured
                ? 'Signing in...'
                : 'Saving password...'
              : configured
                ? 'Sign in'
                : 'Set password & continue'}
          </button>
        </form>
      </div>
    </div>
  );
}
