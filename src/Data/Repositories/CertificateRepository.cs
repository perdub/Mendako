using Mendako.Models;
using Microsoft.EntityFrameworkCore;

namespace Mendako.Repositories
{
    public class CertificateRepository(AppContext appContext)
    {
        public async Task<IReadOnlyList<TlsCertificate>> GetAllAsync(CancellationToken cancellationToken = default)
        {
            return await appContext.Certificates
                .AsNoTracking()
                .Where(c => !c.IsDeleted)
                .OrderByDescending(c => c.IssuedAtUtc)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<TlsCertificate?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return await appContext.Certificates
                .FirstOrDefaultAsync(c => c.Id == id && !c.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<TlsCertificate> AddAsync(TlsCertificate certificate, CancellationToken cancellationToken = default)
        {
            certificate.UpdatedAtUtc = DateTime.UtcNow;
            appContext.Certificates.Add(certificate);
            await appContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return certificate;
        }

        public async Task UpdateAsync(TlsCertificate certificate, CancellationToken cancellationToken = default)
        {
            certificate.UpdatedAtUtc = DateTime.UtcNow;
            appContext.Certificates.Update(certificate);
            await appContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var existing = await appContext.Certificates
                .FirstOrDefaultAsync(c => c.Id == id && !c.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                return false;
            }

            appContext.Certificates.Remove(existing);
            await appContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
    }
}
