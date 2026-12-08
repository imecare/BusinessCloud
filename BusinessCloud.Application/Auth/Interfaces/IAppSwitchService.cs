using BusinessCloud.Application.Auth.Dtos;

namespace BusinessCloud.Application.Auth.Interfaces;

public interface IAppSwitchService
{
    Task<IReadOnlyList<AppSwitchApplicationResponse>> GetApplicationsAsync(
        string userId, string tenantId, CancellationToken cancellationToken);

    Task<AppSwitchLinkResponse> CreateAsync(
        string userId, string tenantId, string targetModule, DateTimeOffset sessionExpiresAt,
        CancellationToken cancellationToken);

    Task<AppSwitchSessionResponse> RedeemAsync(
        string code, string targetModule, CancellationToken cancellationToken);
}
