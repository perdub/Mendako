import { useState, type FormEvent } from 'react';
import { Eye, EyeOff, Lock, RefreshCw } from 'lucide-react';
import { api, type AuthStatus } from '../api/client';

interface AuthPageProps {
  configured: boolean;
  onAuthenticated: (next: AuthStatus) => void;
}

function generateStrongPassword(length = 20): string {
  const chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*';
  const buf = new Uint32Array(length);
  crypto.getRandomValues(buf);
  let out = '';
  for (let i = 0; i < length; i += 1) {
    out += chars[buf[i] % chars.length];
  }
  return out;
}

export function AuthPage({ configured, onAuthenticated }: AuthPageProps) {
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [showPassword, setShowPassword] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const handleGenerate = () => {
    const generated = generateStrongPassword(20);
    setPassword(generated);
    setConfirmPassword(generated);
    setShowPassword(true);
    setError(null);
    if (navigator.clipboard) {
      navigator.clipboard.writeText(generated).catch(() => {});
    }
    setNotice('Generated strong 20-character password and copied to clipboard.');
  };

  const handleSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setNotice(null);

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
      setNotice(
        configured
          ? 'Authenticated. Opening control panel...'
          : 'Administrator password saved. Opening control panel...',
      );
      onAuthenticated(result);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Authentication failed.');
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div className="flex min-h-screen flex-col items-center justify-center bg-[#181818] px-6 py-12 text-[#d4d4d4] antialiased">
      <div className="w-full max-w-sm space-y-6">
        {/* Brand & Heading */}
        <div className="space-y-3">
          <div className="flex h-10 w-10 items-center justify-center overflow-hidden rounded-xl bg-[var(--accent)]/15 ring-1 ring-[var(--accent)]/30">
            <img src="/icon.png" alt="Mendako" className="h-7 w-7 object-contain" />
          </div>
          <div className="space-y-1">
            <h1 className="text-2xl font-semibold tracking-tight text-white">
              {configured ? 'Sign in to Mendako' : 'Create administrator password'}
            </h1>
            <p className="text-sm leading-relaxed text-zinc-400">
              {configured
                ? 'Enter your administrator password to open the control panel.'
                : 'Protect your control panel before opening DNS and ingress ports.'}
            </p>
          </div>
        </div>

        {/* Form */}
        <form onSubmit={(e) => void handleSubmit(e)} className="space-y-4" noValidate>
          <div>
            <div className="flex items-center justify-between">
              <label htmlFor="auth-password" className="block text-xs font-medium text-zinc-400">
                {configured ? 'Administrator password' : 'New administrator password'}
              </label>
              {!configured && (
                <button
                  type="button"
                  onClick={handleGenerate}
                  className="inline-flex items-center gap-1 text-xs font-medium text-[var(--accent)] hover:underline"
                >
                  <RefreshCw className="h-3 w-3" aria-hidden="true" />
                  Generate password
                </button>
              )}
            </div>
            <div className="relative mt-1.5">
              <Lock
                className="pointer-events-none absolute left-3.5 top-3 h-4 w-4 text-zinc-400"
                aria-hidden="true"
              />
              <input
                id="auth-password"
                type={showPassword ? 'text' : 'password'}
                autoFocus
                autoComplete={configured ? 'current-password' : 'new-password'}
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                placeholder={configured ? 'Enter password' : 'At least 6 characters'}
                className="w-full rounded-lg border border-[#333333] bg-[#141414] py-2.5 pl-10 pr-10 text-sm text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
              <button
                type="button"
                onClick={() => setShowPassword((v) => !v)}
                aria-label={showPassword ? 'Hide password' : 'Show password'}
                title={showPassword ? 'Hide password' : 'Show password'}
                className="absolute right-3 top-2.5 rounded p-0.5 text-zinc-400 hover:text-white"
              >
                {showPassword ? (
                  <EyeOff className="h-4 w-4" aria-hidden="true" />
                ) : (
                  <Eye className="h-4 w-4" aria-hidden="true" />
                )}
              </button>
            </div>
          </div>

          {!configured && (
            <div>
              <label htmlFor="auth-confirm" className="block text-xs font-medium text-zinc-400">
                Confirm password
              </label>
              <input
                id="auth-confirm"
                type={showPassword ? 'text' : 'password'}
                autoComplete="new-password"
                value={confirmPassword}
                onChange={(e) => setConfirmPassword(e.target.value)}
                placeholder="Repeat password"
                className="mt-1.5 w-full rounded-lg border border-[#333333] bg-[#141414] px-3.5 py-2.5 text-sm text-white placeholder:text-zinc-500 focus:border-[var(--accent)] focus:outline-none"
              />
            </div>
          )}

          {error && (
            <div className="rounded-lg border border-red-700/60 bg-red-950/40 px-3.5 py-2.5 text-xs text-red-300">
              {error}
            </div>
          )}
          {notice && (
            <div className="rounded-lg border border-emerald-700/60 bg-emerald-950/40 px-3.5 py-2.5 text-xs text-emerald-300">
              {notice}
            </div>
          )}

          <button
            type="submit"
            disabled={submitting}
            className="w-full rounded-lg bg-[var(--accent)] py-2.5 text-sm font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)] disabled:opacity-60"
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
