using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using MTC_System.Common;
using MTC_System.DTOs.Payments;

namespace MTC_System.Services;

public interface IVnPayService
{
    Task<ApiResponse<VnPayCreatePaymentResponseDto>> CreatePaymentUrlAsync(
        VnPayCreatePaymentRequestDto dto,
        UserScopeContext scope,
        string clientIp,
        string fallbackReturnUrl,
        CancellationToken ct = default);

    Task<VnPayCallbackResultDto> ProcessReturnAsync(
        IQueryCollection query,
        CancellationToken ct = default);

    Task<VnPayIpnResponseDto> ProcessIpnAsync(
        IQueryCollection query,
        CancellationToken ct = default);
}
