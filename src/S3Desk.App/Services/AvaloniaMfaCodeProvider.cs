using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using S3Desk.Core.Abstractions;
using S3Desk.Core.Models;

namespace S3Desk.App.Services;

/// <summary>
/// Prompts the user on the Avalonia UI thread for a 6-digit MFA TOTP code
/// whenever AWS STS AssumeRole requires MFA authentication.
/// Resolves IDialogService lazily via IServiceProvider to avoid circular DI dependencies
/// with MultiAccountConnectionPool / AwsCloudFrontService / AwsIamService.
/// </summary>
public sealed class AvaloniaMfaCodeProvider(IServiceProvider serviceProvider) : IMfaCodeProvider
{
    public string? RequestMfaTokenCode(AccountProfile profile, string mfaSerialNumber)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return null;
        }

        return Dispatcher.UIThread.InvokeAsync(() =>
        {
            var dialogs = serviceProvider.GetRequiredService<IDialogService>();
            return dialogs.ShowPromptAsync(
                $"AWS STS MFA Required — {profile.DisplayName}",
                $"Enter the 6-digit MFA code for device:\n{mfaSerialNumber}",
                "MFA Token Code");
        })
            .GetAwaiter()
            .GetResult();
    }
}
