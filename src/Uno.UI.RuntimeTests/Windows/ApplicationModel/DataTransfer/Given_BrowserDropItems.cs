#if HAS_UNO
#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Uno.UI.RuntimeTests.Helpers;
using Uno.UI.RuntimeTests.Tests.Windows_UI_Xaml_Automation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Uno.UI.RuntimeTests.Tests;

// A drag from outside the page can't be made in a test: these dispatch DragEvents whose DataTransfer is built by script. Such files are not
// backed by files on disk, so in Chromium getAsFileSystemHandle() resolves to null for them, and their content comes from getAsFile().
[TestClass]
[RunsOnUIThread]
[PlatformCondition(ConditionMode.Include, RuntimeTestPlatforms.Wasm)]
public class Given_BrowserDropItems
{
	[TestMethod]
	public async Task When_Dropped_Files_Have_No_Handle()
	{
		// getAsFileSystemHandle() resolves to null for a file not backed by a file on disk (a script-made File, for example).
		var files = "make([['first.txt', 'text/plain', 'one'], ['second.png', 'image/png', 'png!']])";
		var result = await DropAsync(enter: files, drop: files);

		CollectionAssert.AreEqual(new[] { "first.txt", "second.png" }, result.Names);
		CollectionAssert.AreEqual(new[] { "3", "4" }, result.Sizes);

		// Bitmap is read from a single image: whether a drop of several files offers it is a separate rule.
		var image = "make([['single.png', 'image/png', 'png!']])";
		result = await DropAsync(enter: image, drop: image);

		CollectionAssert.AreEqual(new[] { "single.png" }, result.Names);
		Assert.AreEqual("4 bytes", result.Bitmap);
	}

	[TestMethod]
	public async Task When_Drop_Lists_More_Items_Than_Enter()
	{
		// Safari lists at most one item at dragenter, and every item at the drop. Strings, so that no file handle is involved.
		var result = await DropAsync(
			enter: "strings([['text/plain', 'https://example.com/page']])",
			drop: "strings([['text/plain', 'https://example.com/page'], ['text/uri-list', 'https://example.com/page']])");

		Assert.IsTrue(result.DropFormats.Contains(StandardDataFormats.WebLink), string.Join(", ", result.DropFormats));
		Assert.AreEqual("https://example.com/page", result.WebLink);
		Assert.AreEqual("https://example.com/page", result.Text);
	}

	[TestMethod]
	public async Task When_Enter_Lists_No_Items_But_Has_Files()
	{
		// Safari lists no item at dragenter when the item's type is empty, while dataTransfer.types still contains "Files".
		var result = await DropAsync(
			enter: "({ items: { length: 0 }, types: ['Files'], effectAllowed: 'all', dropEffect: 'none' })",
			drop: "make([['notes', '', 'hello']])");

		Assert.IsTrue(result.DragOverFormats.Contains(StandardDataFormats.StorageItems), string.Join(", ", result.DragOverFormats));
		CollectionAssert.AreEqual(new[] { "notes" }, result.Names);
		CollectionAssert.AreEqual(new[] { "5" }, result.Sizes);
		Assert.IsFalse(result.DropFormats.Contains(StandardDataFormats.Bitmap), string.Join(", ", result.DropFormats));
	}

	private static async Task<DropResult> DropAsync(string enter, string drop)
	{
		var target = new Border { Width = 200, Height = 200, AllowDrop = true, Background = new SolidColorBrush(Colors.LightGreen) };
		var result = new DropResult();
		var dropped = new TaskCompletionSource();

		target.DragOver += (s, e) =>
		{
			result.DragOverFormats = e.DataView.AvailableFormats.ToArray();
			e.AcceptedOperation = e.DataView.AvailableFormats.Count > 0 ? DataPackageOperation.Copy : DataPackageOperation.None;
		};
		target.Drop += async (s, e) =>
		{
			try
			{
				result.Dropped = true;
				result.DropFormats = e.DataView.AvailableFormats.ToArray();
				if (e.DataView.Contains(StandardDataFormats.Bitmap))
				{
					using var stream = await (await e.DataView.GetBitmapAsync()).OpenReadAsync();
					result.Bitmap = $"{stream.Size} bytes";
				}

				if (e.DataView.Contains(StandardDataFormats.Text))
				{
					result.Text = await e.DataView.GetTextAsync();
				}

				if (e.DataView.Contains(StandardDataFormats.WebLink))
				{
					result.WebLink = (await e.DataView.GetWebLinkAsync()).ToString();
				}

				if (e.DataView.Contains(StandardDataFormats.StorageItems))
				{
					foreach (var item in await e.DataView.GetStorageItemsAsync())
					{
						result.Names.Add(item.Name);
						result.Sizes.Add((await ((StorageFile)item).GetBasicPropertiesAsync()).Size.ToString(CultureInfo.InvariantCulture));
					}
				}

				dropped.TrySetResult();
			}
			catch (Exception ex)
			{
				dropped.TrySetException(ex);
			}
		};

		var bounds = await UITestHelper.Load(target);
		var x = (bounds.Left + bounds.Width / 2).ToString(CultureInfo.InvariantCulture);
		var y = (bounds.Top + bounds.Height / 2).ToString(CultureInfo.InvariantCulture);

		WasmSemanticDomHelper.InvokeBrowserJs(
			"(function(){" +
			"const make = files => { const dt = new DataTransfer(); for (const [name, type, content] of files) dt.items.add(new File([content], name, { type })); return dt; };" +
			"const strings = values => { const dt = new DataTransfer(); for (const [type, value] of values) dt.items.add(value, type); return dt; };" +
			$"const fire = (type, dataTransfer) => {{ const ev = new DragEvent(type, {{ bubbles: true, cancelable: true, clientX: {x}, clientY: {y} }});" +
			" Object.defineProperty(ev, 'dataTransfer', { value: dataTransfer }); document.dispatchEvent(ev); };" +
			$"const enter = {enter};" +
			"fire('dragenter', enter); fire('dragover', enter); fire('dragover', enter);" +
			$"fire('drop', {drop});" +
			"return 'ok';" +
			"})()");

		try
		{
			await dropped.Task.WaitAsync(TimeSpan.FromSeconds(10));
		}
		catch (TimeoutException) when (!result.Dropped)
		{
			Assert.Fail("No Drop was raised: the drag was not accepted. DragOver formats: " + string.Join(", ", result.DragOverFormats));
		}

		return result;
	}

	private sealed class DropResult
	{
		public string[] DragOverFormats { get; set; } = [];

		public string[] DropFormats { get; set; } = [];

		public bool Dropped { get; set; }

		public string? Bitmap { get; set; }

		public string? Text { get; set; }

		public string? WebLink { get; set; }

		public List<string> Names { get; } = [];

		public List<string> Sizes { get; } = [];
	}
}
#endif
