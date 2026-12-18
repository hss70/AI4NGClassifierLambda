using AI4NGClassifierLambda.Models;

namespace AI4NGClassifierLambda.Interfaces;

public interface IMvepClassifierService
{
    Task<IReadOnlyList<MvepClassifier>> GetAllAsync(string userId, CancellationToken cancellationToken = default);
    Task<MvepClassifier?> GetByIdAsync(string userId, long classifierId, CancellationToken cancellationToken = default);
    Task<MvepClassifier?> GetBySessionAsync(string userId, long sessionId, CancellationToken cancellationToken = default);
}
