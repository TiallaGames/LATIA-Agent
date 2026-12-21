using System.Threading.Tasks;

namespace LLATIA.Core.Identity;

public interface ISecureTokenVault
{
    Task SaveTokenAsync(string token);

    Task<string?> ReadTokenAsync();

    Task ClearTokenAsync();
}
