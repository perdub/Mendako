using Mendako.Models;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class SettingsRepository(AppContext appContext)
    {
        public async Task Write(string key, string value)
        {
            var pair = await appContext.Settings
                .Where(a => a.Key.Equals(key))
                .FirstOrDefaultAsync()
                .ConfigureAwait(false);

            if (pair is null)
            {
                appContext.Settings.Add(new KeyValue
                {
                    Key = key,
                    Value = value,
                    UpdatedAtUtc = DateTime.UtcNow,
                });
            }
            else
            {
                pair.Value = value;
                pair.UpdatedAtUtc = DateTime.UtcNow;
            }

            await appContext.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task<string?> Read(string key)
        {
            var pair = await appContext.Settings
                .Where(a => a.Key.Equals(key))
                .FirstOrDefaultAsync()
                .ConfigureAwait(false);
            return pair?.Value;
        }

        public async Task<KeyValue?> ReadEntry(string key, CancellationToken cancellationToken = default)
        {
            return await appContext.Settings
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Key == key, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<KeyValue>> ReadAll(CancellationToken cancellationToken = default)
        {
            return await appContext.Settings
                .AsNoTracking()
                .OrderBy(a => a.Key)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
