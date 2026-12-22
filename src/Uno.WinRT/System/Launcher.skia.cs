#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

using Uno.Extensions;
using Uno.Extensions.System;
using Uno.Foundation.Extensibility;
using Uno.Foundation.Logging;
using Windows.Storage;

namespace Windows.System
{
	public static partial class Launcher
	{
		private static readonly Lazy<ILauncherExtension?> _launcherExtension = new Lazy<ILauncherExtension?>(() =>
		{
			if (ApiExtensibility.CreateInstance<ILauncherExtension>(typeof(Launcher), out var launcherExtension))
			{
				return launcherExtension;
			}
			return null;
		});

		internal static async Task<bool> LaunchUriPlatformAsync(Uri uri)
		{
			if (_launcherExtension.Value != null)
			{
				return await _launcherExtension.Value.LaunchUriAsync(uri);
			}
			return await LaunchUriFallbackAsync(uri);
		}

		internal static Task<bool> LaunchFolderPlatformAsync(IStorageFolder folder, FolderLauncherOptions? options)
		{
			if (folder is not StorageFolder storageFolder || string.IsNullOrWhiteSpace(storageFolder.Path))
			{
				return Task.FromResult(false);
			}

			var path = storageFolder.Path;
			if (!Directory.Exists(path))
			{
				return Task.FromResult(false);
			}

			try
			{
				// xdg-open is the freedesktop entry point for opening a folder in the user's
				// file manager. FolderLauncherOptions.ItemsToSelect has no direct xdg-open
				// equivalent; open the containing folder instead.
				var processStartInfo = new ProcessStartInfo("xdg-open")
				{
					UseShellExecute = false,
				};
				processStartInfo.ArgumentList.Add(path);

				using var process = new Process { StartInfo = processStartInfo };
				return Task.FromResult(process.Start());
			}
			catch (Exception ex)
			{
				if (typeof(Launcher).Log().IsEnabled(LogLevel.Error))
				{
					typeof(Launcher).Log().LogError($"Could not launch folder '{path}' - {ex}");
				}
				return Task.FromResult(false);
			}
		}

		private static Task<bool> LaunchUriFallbackAsync(Uri uri)
		{
			try
			{
				var processStartInfo = new ProcessStartInfo(uri.OriginalString)
				{
					UseShellExecute = true,
					Verb = "open"
				};

				var process = new Process();
				process.StartInfo = processStartInfo;
				return Task.FromResult(process.Start());
			}
			catch (Exception ex)
			{
				if (typeof(Launcher).Log().IsEnabled(LogLevel.Error))
				{
					typeof(Launcher).Log().LogError($"Could not launch URI - {ex}");
				}
				return Task.FromResult(false);
			}
		}

		internal static async Task<LaunchQuerySupportStatus> QueryUriSupportPlatformAsync(
			Uri uri,
			LaunchQuerySupportType launchQuerySupportType)
		{
			if (_launcherExtension.Value != null)
			{
				return await _launcherExtension.Value.QueryUriSupportAsync(uri, launchQuerySupportType);
			}
			throw new NotImplementedException("QueryUriSupportAsync is not implemented on this platform");
		}
	}
}
