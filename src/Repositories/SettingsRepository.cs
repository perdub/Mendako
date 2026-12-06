using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class SettingsRepository(AppContext appContext)
    {

        public async Task Write(string key, string value) {
            Models.KeyValue? pair = await appContext.Settings.Where(a => a.Key.Equals(key)).FirstOrDefaultAsync();
            if(pair is null)
            {
                appContext.Settings.Add(new Models.KeyValue { Key = key, Value = value });
            }
            else
            {
                pair.Value = value;
            }
            await appContext.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task<string?> Read(string key) {
            var pair = await appContext.Settings.Where(a => a.Key.Equals(key)).FirstOrDefaultAsync();
            return pair?.Value;
        }
    }
}
