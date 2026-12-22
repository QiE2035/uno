#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Extensions.Logging;
using Uno.Extensions;
using Uno.Logging;
using Uno.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Uno.UI.WebView.X11;

/// <summary>
/// <c>WebResourceRequested</c> for the X11 backend.
/// WebKitGTK cannot replace a response body: <c>WebKitResponsePolicyDecision</c> only allows, ignores or
/// downloads the request, and a custom URI scheme only covers non-http schemes. What it can do is answer a
/// request we hand it. A filtered navigation is therefore rewritten to a loopback HTTP endpoint of our
/// own, and every request arriving there is raised as <c>WebResourceRequested</c>; a request nobody answers
/// is proxied to the original URL unchanged. A page fetch covered by a filter uses the script-message
/// bridge instead, because WebKitGTK blocks https pages from fetching http loopback endpoints as mixed
/// content; that bridge raises the same event and delivers the response back to the page.
/// </summary>
public partial class X11NativeWebView : ISupportsWebResourceRequested
{
	/// <summary>Suffix that carries the original host in a loopback request.</summary>
	private const string LoopbackSuffix = ".localhost";

	private static readonly HttpClient ProxyClient = new(new SocketsHttpHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All });

	private readonly List<WebResourceFilter> _webResourceFilters = [];
	private readonly ConcurrentDictionary<string, bool> _interceptedHosts = new(StringComparer.OrdinalIgnoreCase);
	private InterceptServer? _interceptServer;
	private WebKit.UserScript? _webResourceInterceptUserScript;
	private readonly SemaphoreSlim _webResourceRequestGate = new(1, 1);

	public event EventHandler<CoreWebView2WebResourceRequestedEventArgs>? WebResourceRequested;

	public void AddWebResourceRequestedFilter(
		string uri,
		CoreWebView2WebResourceContext resourceContext,
		CoreWebView2WebResourceRequestSourceKinds requestSourceKinds)
	{
		lock (_webResourceFilters)
		{
			_webResourceFilters.Add(new WebResourceFilter(uri, resourceContext, requestSourceKinds));
		}

		// A page's own fetch to a filtered origin is routed through the provider's script-message
		// bridge (see BuildWebResourceInterceptScript). Remember the original scheme for navigations
		// that still go through the loopback endpoint.
		if (Uri.TryCreate(uri, UriKind.Absolute, out var filterUri)
			&& (filterUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || filterUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
		{
			_interceptedHosts[filterUri.Host] = filterUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
		}

		_interceptServer ??= InterceptServer.Start(this);
		UpdateWebResourceInterceptScript();
	}

	public void RemoveWebResourceRequestedFilter(
		string uri,
		CoreWebView2WebResourceContext resourceContext,
		CoreWebView2WebResourceRequestSourceKinds requestSourceKinds)
	{
		lock (_webResourceFilters)
		{
			_webResourceFilters.RemoveAll(f => f.Matches(uri, resourceContext, requestSourceKinds));
		}
		UpdateWebResourceInterceptScript();
	}

	/// <summary>
	/// Installs the document-start shim that relays page fetch requests covered by a filter through the
	/// script-message bridge to the <c>WebResourceRequested</c> handler. A filtered resource requested by
	/// page script never goes through <see cref="ProcessNavigation(Uri)"/>, so without this the handler
	/// never sees it.
	/// </summary>
	private void UpdateWebResourceInterceptScript()
	{
		string[] patterns;
		lock (_webResourceFilters)
		{
			patterns = _webResourceFilters.Select(f => f.Uri).ToArray();
		}

		var source = BuildWebResourceInterceptScript(patterns);

		RunOnGtkThread(() =>
		{
			if (_webResourceInterceptUserScript is { } previous)
			{
				_webview.UserContentManager.RemoveScript(previous);
				_webResourceInterceptUserScript = null;
			}

			if (patterns.Length > 0)
			{
				var script = new WebKit.UserScript(source, WebKit.UserContentInjectedFrames.AllFrames, WebKit.UserScriptInjectionTime.Start, null, null);
				_webview.UserContentManager.AddScript(script);
				_webResourceInterceptUserScript = script;
			}

			// Filters can be added or removed after a document is loaded; update that document too.
			try
			{
				_webview.RunJavascript(source);
			}
			catch (Exception ex)
			{
				if (this.Log().IsEnabled(LogLevel.Warning))
				{
					this.Log().Warn($"Unable to update the WebResourceRequested shim in the current document: {ex.Message}");
				}
			}
		});
	}

	private static string BuildWebResourceInterceptScript(string[] patterns)
	{
		var patternsJson = JsonSerializer.Serialize(patterns);
		return """
			(function () {
				var cfg = window.__unoWebResourceIntercept = window.__unoWebResourceIntercept || {};
				cfg.patterns = __PATTERNS__;

				function matches(pattern, url) {
					if (!pattern) { return true; }
					var segments = pattern.split('*');
					var index = 0;
					for (var i = 0; i < segments.length; i++) {
						var segment = segments[i];
						if (segment.length === 0) { continue; }
						var found = url.toLowerCase().indexOf(segment.toLowerCase(), index);
						if (found < 0) { return false; }
						index = found + segment.length;
					}
					return true;
				}

				function isIntercepted(raw) {
					var c = window.__unoWebResourceIntercept;
					if (!c || !c.patterns || !c.patterns.length) { return false; }
					var absolute;
					try { absolute = new URL(String(raw), document.baseURI).href; } catch (e) { return false; }
					var parsed;
					try { parsed = new URL(absolute); } catch (e) { return false; }
					if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') { return false; }
					for (var i = 0; i < c.patterns.length; i++) {
						if (matches(c.patterns[i], absolute)) { return true; }
					}
					return false;
				}

				function resolveUrl(input) {
					try {
						if (typeof input === 'string') { return new URL(input, document.baseURI).href; }
						if (typeof URL !== 'undefined' && input instanceof URL) { return input.href; }
						if (input && typeof input.url === 'string') { return input.url; }
					} catch (e) { }
					return null;
				}

				if (window.__unoWebResourceBridgeInstalled) { return; }
				window.__unoWebResourceBridgeInstalled = true;

				function bytesToBase64(bytes) {
					var binary = '';
					var chunk = 0x8000;
					for (var i = 0; i < bytes.length; i += chunk) {
						binary += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
					}
					return btoa(binary);
				}

				function base64ToBytes(text) {
					var binary = atob(text);
					var bytes = new Uint8Array(binary.length);
					for (var i = 0; i < binary.length; i++) { bytes[i] = binary.charCodeAt(i); }
					return bytes;
				}

				var pending = Object.create(null);
				var nextId = 1;

				window.__unoWebResourceBridgeDispatch = function (message) {
					if (!message || message.kind !== '__uno_resource_response') { return; }
					var entry = pending[message.id];
					if (!entry) { return; }
					delete pending[message.id];
					if (message.error) {
						entry.reject(new TypeError('Failed to fetch'));
						return;
					}
					try {
						var headers = new Headers();
						(message.headers || []).forEach(function (header) {
							try { headers.append(header[0], header[1]); } catch (e) { }
						});
						var status = message.status || 200;
						var body = null;
						if (status !== 204 && status !== 205 && status !== 304) {
							body = base64ToBytes(message.body || '');
						}
						entry.resolve(new Response(body, {
							status: status,
							statusText: message.statusText || '',
							headers: headers
						}));
					} catch (e) {
						entry.reject(new TypeError('Failed to fetch'));
					}
				};

				var nativeFetch = window.fetch;
				if (nativeFetch) {
					window.fetch = function (input, init) {
						var resolved = resolveUrl(input);
						if (!resolved || !isIntercepted(resolved)) {
							return nativeFetch.call(this, input, init);
						}
						if (!window.webkit || !window.webkit.messageHandlers || !window.webkit.messageHandlers.unoWebView) {
							return nativeFetch.call(this, input, init);
						}

						var request;
						try {
							request = new Request(input, init);
						} catch (e) {
							return nativeFetch.call(this, input, init);
						}

						var method = request.method;
						var headers = [];
						request.headers.forEach(function (value, name) { headers.push([name, value]); });
						return request.arrayBuffer().then(function (buffer) {
							var body = bytesToBase64(new Uint8Array(buffer));
							return new Promise(function (resolve, reject) {
								var id = nextId++;
								pending[id] = { resolve: resolve, reject: reject };
								try {
									window.webkit.messageHandlers.unoWebView.postMessage(JSON.stringify({
										kind: '__uno_resource_request',
										id: id,
										url: request.url,
										method: method,
										headers: headers,
										body: body
									}));
								} catch (e) {
									delete pending[id];
									reject(new TypeError('Failed to fetch'));
								}
							});
						});
					};
				}

				// WebKitGTK doesn't route XMLHttpRequest through WebResourceRequested, so filtered
				// page XHRs would otherwise go to the network instead of the app's handler. Bridge
				// them through the same fetching path as fetch(), keeping the native XHR object
				// (event listeners, responseType and withCredentials continue to work).
				var nativeOpen = XMLHttpRequest.prototype.open;
				var nativeSend = XMLHttpRequest.prototype.send;
				var nativeAbort = XMLHttpRequest.prototype.abort;
				var nativeSetRequestHeader = XMLHttpRequest.prototype.setRequestHeader;
				var nativeGetAllResponseHeaders = XMLHttpRequest.prototype.getAllResponseHeaders;
				var nativeGetResponseHeader = XMLHttpRequest.prototype.getResponseHeader;
				var nativeOverrideMimeType = XMLHttpRequest.prototype.overrideMimeType;

				function fireXhrEvent(xhr, type, loaded, total) {
					try {
						var event;
						if (type === 'readystatechange') {
							event = new Event('readystatechange');
						} else if (typeof ProgressEvent === 'function') {
							event = new ProgressEvent(type, {
								lengthComputable: typeof total === 'number' && total > 0,
								loaded: loaded || 0,
								total: total || 0
							});
						} else {
							event = new Event(type);
						}
						xhr.dispatchEvent(event);
					} catch (e) { }
				}

				function clearXhrOverrides(xhr) {
					try {
						delete xhr.readyState;
						delete xhr.status;
						delete xhr.statusText;
						delete xhr.responseURL;
						delete xhr.responseText;
						delete xhr.response;
						delete xhr.responseXML;
					} catch (e) { }
				}

				function installXhrOverrides(xhr) {
					Object.defineProperty(xhr, 'readyState', { configurable: true, get: function () { return xhr.__unoXhr.readyState; } });
					Object.defineProperty(xhr, 'status', { configurable: true, get: function () { return xhr.__unoXhr.status; } });
					Object.defineProperty(xhr, 'statusText', { configurable: true, get: function () { return xhr.__unoXhr.statusText; } });
					Object.defineProperty(xhr, 'responseURL', { configurable: true, get: function () { return xhr.__unoXhr.responseURL; } });
					Object.defineProperty(xhr, 'responseText', { configurable: true, get: function () { return xhr.__unoXhr.responseText; } });
					Object.defineProperty(xhr, 'response', { configurable: true, get: function () { return xhr.__unoXhr.response; } });
					Object.defineProperty(xhr, 'responseXML', { configurable: true, get: function () { return null; } });
				}

				function serializeXhrHeaders(headers) {
					var lines = [];
					headers.forEach(function (value, name) { lines.push(name + ': ' + value); });
					return lines.join('\r\n');
				}

				XMLHttpRequest.prototype.open = function (method, url, async, user, password) {
					var previous = this.__unoXhr;
					if (previous) {
						previous.aborted = true;
						previous.done = true;
						if (previous.timer) { clearTimeout(previous.timer); previous.timer = 0; }
					}
					this.__unoXhr = null;
					clearXhrOverrides(this);

					var resolved = resolveUrl(url);
					var intercepted = resolved
						&& isIntercepted(resolved)
						&& (async === undefined || async !== false)
						&& window.webkit
						&& window.webkit.messageHandlers
						&& window.webkit.messageHandlers.unoWebView;
					if (!intercepted) {
						return nativeOpen.apply(this, arguments);
					}

					this.__unoXhr = {
						method: String(method || 'GET').toUpperCase(),
						url: resolved,
						headers: [],
						responseHeaders: '',
						status: 0,
						statusText: '',
						readyState: 1,
						responseURL: '',
						responseText: '',
						response: null,
						done: false,
						aborted: false,
						timer: 0,
						controller: null
					};
					installXhrOverrides(this);
					fireXhrEvent(this, 'readystatechange');
				};

				XMLHttpRequest.prototype.setRequestHeader = function (name, value) {
					var s = this.__unoXhr;
					if (!s) {
						return nativeSetRequestHeader.apply(this, arguments);
					}
					if (s.readyState !== 1 || s.done) {
						throw new DOMException("Failed to execute 'setRequestHeader' on 'XMLHttpRequest': The object's state must be OPENED.", 'InvalidStateError');
					}
					var key = String(name);
					var text = String(value);
					for (var i = 0; i < s.headers.length; i++) {
						if (s.headers[i][0].toLowerCase() === key.toLowerCase()) {
							s.headers[i][1] += ', ' + text;
							return;
						}
					}
					s.headers.push([key, text]);
				};

				XMLHttpRequest.prototype.send = function (body) {
					var s = this.__unoXhr;
					if (!s) {
						return nativeSend.apply(this, arguments);
					}
					if (s.readyState !== 1 || s.done) {
						throw new DOMException("Failed to execute 'send' on 'XMLHttpRequest': The object's state must be OPENED.", 'InvalidStateError');
					}
					var xhr = this;
					fireXhrEvent(xhr, 'loadstart');
					if (typeof AbortController === 'function') {
						s.controller = new AbortController();
					}
					var init = { method: s.method, headers: s.headers };
					if (s.controller) {
						init.signal = s.controller.signal;
					}
					if (body !== undefined && body !== null && s.method !== 'GET' && s.method !== 'HEAD') {
						init.body = body;
					}
					if (xhr.withCredentials) {
						init.credentials = 'include';
					}
					if (xhr.timeout > 0) {
						s.timer = setTimeout(function () {
							if (s.done) { return; }
							s.aborted = true;
							s.done = true;
							s.readyState = 4;
							s.status = 0;
							if (s.controller) { try { s.controller.abort(); } catch (e) { } }
							fireXhrEvent(xhr, 'readystatechange');
							fireXhrEvent(xhr, 'timeout');
							fireXhrEvent(xhr, 'loadend');
						}, xhr.timeout);
					}
					var finish = function (type) {
						if (s.done) { return; }
						s.done = true;
						if (s.timer) { clearTimeout(s.timer); s.timer = 0; }
						s.readyState = 4;
						fireXhrEvent(xhr, 'readystatechange');
						if (type) { fireXhrEvent(xhr, type); }
						fireXhrEvent(xhr, 'loadend');
					};
					window.fetch(s.url, init).then(function (response) {
						if (s.aborted || s.done) { return null; }
						s.status = response.status;
						s.statusText = response.statusText;
						s.responseURL = response.url || s.url;
						s.responseHeaders = serializeXhrHeaders(response.headers);
						s.readyState = 3;
						fireXhrEvent(xhr, 'readystatechange');
						fireXhrEvent(xhr, 'progress');
						var responseType = xhr.responseType || '';
						if (responseType === 'arraybuffer') {
							return response.arrayBuffer().then(function (value) {
								if (s.aborted) { return; }
								s.response = value;
								s.responseText = '';
							});
						}
						if (responseType === 'blob') {
							return response.blob().then(function (value) {
								if (s.aborted) { return; }
								s.response = value;
								s.responseText = '';
							});
						}
						if (responseType === 'json') {
							return response.text().then(function (text) {
								if (s.aborted) { return; }
								s.responseText = text;
								try { s.response = JSON.parse(text); } catch (e) { s.response = null; }
							});
						}
						return response.text().then(function (text) {
							if (s.aborted) { return; }
							s.responseText = text;
							s.response = text;
						});
					}).then(function () {
						if (s.aborted || s.done) { return; }
						finish('load');
					}).catch(function () {
						if (s.aborted || s.done) { return; }
						s.status = 0;
						s.statusText = '';
						s.responseText = '';
						s.response = null;
						finish('error');
					});
				};

				XMLHttpRequest.prototype.abort = function () {
					var s = this.__unoXhr;
					if (!s) {
						return nativeAbort.apply(this, arguments);
					}
					if (s.done) {
						s.aborted = true;
						return;
					}
					s.aborted = true;
					if (s.controller) { try { s.controller.abort(); } catch (e) { } }
					if (s.timer) { clearTimeout(s.timer); s.timer = 0; }
					s.done = true;
					s.readyState = 0;
					s.status = 0;
					s.statusText = '';
					s.responseText = '';
					s.response = null;
					fireXhrEvent(this, 'readystatechange');
					fireXhrEvent(this, 'abort');
					fireXhrEvent(this, 'loadend');
				};

				XMLHttpRequest.prototype.getAllResponseHeaders = function () {
					var s = this.__unoXhr;
					return s ? s.responseHeaders : nativeGetAllResponseHeaders.apply(this, arguments);
				};

				XMLHttpRequest.prototype.getResponseHeader = function (name) {
					var s = this.__unoXhr;
					if (!s) {
						return nativeGetResponseHeader.apply(this, arguments);
					}
					if (!s.responseHeaders) { return null; }
					var wanted = String(name).toLowerCase();
					var lines = s.responseHeaders.split('\r\n');
					var matched = [];
					for (var i = 0; i < lines.length; i++) {
						var index = lines[i].indexOf(':');
						if (index <= 0) { continue; }
						if (lines[i].slice(0, index).trim().toLowerCase() === wanted) {
							matched.push(lines[i].slice(index + 1).trim());
						}
					}
					return matched.length ? matched.join(', ') : null;
				};

				XMLHttpRequest.prototype.overrideMimeType = function () {
					if (!this.__unoXhr) {
						return nativeOverrideMimeType.apply(this, arguments);
					}
				};
			})();
			""".Replace("__PATTERNS__", patternsJson);
	}

	/// <summary>
	/// Called by <see cref="ProcessNavigation(Uri)"/>: a URI that some filter covers is replaced by the
	/// loopback form, which keeps the original host in the first path segment so every subresource the page
	/// loads comes back through the endpoint as well.
	/// </summary>
	internal bool TryRewriteForInterception(Uri uri, out Uri rewritten)
	{
		rewritten = uri;

		WebResourceFilter[] filters;
		lock (_webResourceFilters)
		{
			filters = [.. _webResourceFilters];
		}

		if (filters.Length == 0 || _interceptServer is not { } server)
		{
			return false;
		}

		var url = uri.AbsoluteUri;
		if (!filters.Any(f => f.MatchesUrl(url)))
		{
			return false;
		}

		_interceptedHosts[uri.Host] = uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase);
		rewritten = new Uri($"http://{uri.Host}{LoopbackSuffix}:{server.Port}{uri.PathAndQuery}");
		return true;
	}

	/// <summary>Rebuilds the URL the app asked for from a loopback request.</summary>
	internal Uri? RebuildOriginalUri(Uri loopbackUri)
	{
		// The original host rides in the loopback host name (<host>.localhost), not in the path: a page
		// that loads "/s.js" resolves against the origin root, and a path prefix would be lost there.
		var host = loopbackUri.Host;
		if (host.EndsWith(LoopbackSuffix, StringComparison.OrdinalIgnoreCase))
		{
			host = host[..^LoopbackSuffix.Length];
		}

		if (string.IsNullOrEmpty(host))
		{
			return null;
		}

		var scheme = _interceptedHosts.TryGetValue(host, out var plain) && plain ? "http" : "https";
		return new Uri($"{scheme}://{host}{loopbackUri.AbsolutePath}{loopbackUri.Query}");
	}

	/// <summary>
	/// Answers one loopback request. A matching filter gets the app's response when the app sets one;
	/// everything else is proxied verbatim, so a page keeps working for the resources nobody intercepts.
	/// </summary>
	internal async Task ServeAsync(HttpListenerContext context, CancellationToken token)
	{
		var loopbackUri = context.Request.Url;
		var originalUri = loopbackUri is null ? null : RebuildOriginalUri(loopbackUri);
		if (originalUri is null)
		{
			context.Response.StatusCode = 400;
			context.Response.Close();
			return;
		}

		if (MatchesFilter(originalUri.AbsoluteUri, WebResourceContextHelper.DetermineResourceContext(originalUri.AbsoluteUri)))
		{
			var body = await ReadRequestBodyAsync(context.Request, token).ConfigureAwait(false);
			var headers = ReadRequestHeaders(context.Request);
			var request = new InterceptedRequest(originalUri, context.Request.HttpMethod, headers, body);
			var response = await RaiseWebResourceRequestedAsync(request, token);
			if (this.Log().IsEnabled(LogLevel.Trace))
			{
				this.Log().Trace($"[webres] answered {originalUri}: {(response is null ? "the app left it to the network" : "content supplied by the app")}");
			}
			if (response is not null)
			{
				await WriteAsync(context, response, token);
				return;
			}
		}

		await ProxyAsync(context, originalUri, token);
	}

	private bool MatchesFilter(string url, CoreWebView2WebResourceContext resourceContext)
	{
		lock (_webResourceFilters)
		{
			return _webResourceFilters.Any(f => f.MatchesUrl(url) && (f.ResourceContext == resourceContext || f.ResourceContext == CoreWebView2WebResourceContext.All));
		}
	}

	private async Task<NativeWebResourceResponse?> RaiseWebResourceRequestedAsync(InterceptedRequest request, CancellationToken token)
	{
		if (WebResourceRequested is not { } handler)
		{
			return null;
		}

		// Concurrent subresource requests are common (fetch + progress + timer). The handler and its
		// deferral are serialized so a request never observes another request's in-flight state.
		await _webResourceRequestGate.WaitAsync(token).ConfigureAwait(false);
		try
		{
			var args = new InterceptedArgs(request);
			try
			{
				// The handler runs on the thread that serves the request; neither the loopback endpoint
				// nor the script-message bridge is the UI thread, so a handler that needs the UI has to
				// marshal (same as any other background callback).
				handler(this, new CoreWebView2WebResourceRequestedEventArgs(args));
			}
			catch (Exception ex)
			{
				if (this.Log().IsEnabled(LogLevel.Error))
				{
					this.Log().Error($"WebResourceRequested handler failed for {request.Uri}", ex);
				}
				return null;
			}

			await args.WaitForCompletionAsync(token).ConfigureAwait(false);
			return args.Response as NativeWebResourceResponse;
		}
		finally
		{
			_webResourceRequestGate.Release();
		}
	}

	private static async Task<byte[]> ReadRequestBodyAsync(HttpListenerRequest request, CancellationToken token)
	{
		if (!request.HasEntityBody)
		{
			return [];
		}

		using var buffer = new MemoryStream();
		await request.InputStream.CopyToAsync(buffer, token).ConfigureAwait(false);
		return buffer.ToArray();
	}

	private static List<KeyValuePair<string, string>> ReadRequestHeaders(HttpListenerRequest request)
	{
		var headers = new List<KeyValuePair<string, string>>();
		foreach (var name in request.Headers.AllKeys)
		{
			if (string.IsNullOrEmpty(name))
			{
				continue;
			}

			foreach (var value in request.Headers.GetValues(name) ?? [])
			{
				headers.Add(new KeyValuePair<string, string>(name, value));
			}
		}
		return headers;
	}

	private static async Task WriteAsync(HttpListenerContext context, NativeWebResourceResponse response, CancellationToken token)
	{
		var target = context.Response;
		target.StatusCode = response.StatusCode;
		if (!string.IsNullOrEmpty(response.ReasonPhrase))
		{
			target.StatusDescription = response.ReasonPhrase;
		}

		foreach (var header in response.Headers)
		{
			try
			{
				target.Headers[header.Key] = header.Value;
			}
			catch (ArgumentException)
			{
				// Restricted headers (Content-Length, Transfer-Encoding) are owned by HttpListener.
			}
		}

		ApplyCors(context);
		if (response.Content is not null)
		{
			await using var body = response.Content.AsStreamForRead();
			await body.CopyToAsync(target.OutputStream, token);
		}

		target.Close();
	}

	/// <summary>
	/// Makes the loopback response readable from the page that asked for it. The page's own origin is
	/// the loopback name, so everything it requests from the real host is cross-origin; without these
	/// headers the browser hands the page a CORS failure and its login call reports a network error.
	/// </summary>
	private static void ApplyCors(HttpListenerContext context)
	{
		var origin = context.Request.Headers["Origin"];
		if (string.IsNullOrEmpty(origin))
		{
			return;
		}

		try
		{
			context.Response.Headers["Access-Control-Allow-Origin"] = origin;
			context.Response.Headers["Access-Control-Allow-Credentials"] = "true";
			context.Response.Headers["Access-Control-Allow-Headers"] = context.Request.Headers["Access-Control-Request-Headers"] ?? "*";
			context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
			context.Response.Headers["Access-Control-Expose-Headers"] = "*";
			context.Response.Headers["Vary"] = "Origin";
		}
		catch (ArgumentException)
		{
			// A restricted header; the response is still readable for simple requests.
		}
	}

	private const string NativeResourceRequestKind = "__uno_resource_request";
	private const string NativeResourceResponseKind = "__uno_resource_response";

	/// <summary>
	/// Handles a page fetch(<c>https://filtered-host/...</c>) relayed by the document-start shim.
	/// WebKitGTK blocks an https page from fetching an http loopback endpoint as mixed content, so
	/// filtered page-initiated subresources are carried over the script-message channel instead.
	/// </summary>
	private bool TryHandleNativeResourceRequest(string payload)
	{
		if (!payload.Contains(NativeResourceRequestKind, StringComparison.Ordinal))
		{
			return false;
		}

		try
		{
			using var document = JsonDocument.Parse(payload);
			var root = document.RootElement;
			if (root.ValueKind == JsonValueKind.String)
			{
				using var inner = JsonDocument.Parse(root.GetString() ?? "{}");
				root = inner.RootElement.Clone();
			}

			if (root.ValueKind != JsonValueKind.Object
				|| !root.TryGetProperty("kind", out var kind)
				|| kind.GetString() != NativeResourceRequestKind)
			{
				return false;
			}

			var id = root.GetProperty("id").GetInt32();
			var url = root.GetProperty("url").GetString() ?? string.Empty;
			var method = root.TryGetProperty("method", out var methodElement) ? methodElement.GetString() ?? "GET" : "GET";
			var headers = new List<KeyValuePair<string, string>>();
			if (root.TryGetProperty("headers", out var headersElement) && headersElement.ValueKind == JsonValueKind.Array)
			{
				foreach (var header in headersElement.EnumerateArray())
				{
					if (header.ValueKind == JsonValueKind.Array && header.GetArrayLength() >= 2)
					{
						var name = header[0].GetString();
						var value = header[1].GetString() ?? string.Empty;
						if (!string.IsNullOrEmpty(name))
						{
							headers.Add(new KeyValuePair<string, string>(name, value));
						}
					}
				}
			}

			var body = Array.Empty<byte>();
			if (root.TryGetProperty("body", out var bodyElement) && bodyElement.ValueKind == JsonValueKind.String)
			{
				var text = bodyElement.GetString();
				if (!string.IsNullOrEmpty(text))
				{
					body = Convert.FromBase64String(text);
				}
			}

			var request = new NativeResourceRequest(id, url, method, headers, body);
			_ = Task.Run(() => ServeNativeResourceRequestAsync(request));
		}
		catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
		{
			if (this.Log().IsEnabled(LogLevel.Warning))
			{
				this.Log().Warn("Couldn't decode a bridged WebResourceRequested request.", e);
			}
		}

		return true;
	}

	private async Task ServeNativeResourceRequestAsync(NativeResourceRequest request)
	{
		try
		{
			if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
			{
				SendNativeResourceError(request.Id, "Invalid URL");
				return;
			}

			NativeResourceResult? result = null;
			if (MatchesFilter(uri.AbsoluteUri, WebResourceContextHelper.DetermineResourceContext(uri.AbsoluteUri)))
			{
				var intercepted = new InterceptedRequest(uri, request.Method, request.Headers, request.Body);
				var response = await RaiseWebResourceRequestedAsync(intercepted, CancellationToken.None);
				if (response is not null)
				{
					result = await ReadNativeResourceResponseAsync(response);
				}
			}

			// A request that the app leaves unanswered keeps the same semantics as WebView2: it goes
			// to the network unchanged.
			result ??= await ProxyNativeResourceAsync(uri, request);
			SendNativeResourceResult(request.Id, result);
		}
		catch (Exception ex)
		{
			if (this.Log().IsEnabled(LogLevel.Error))
			{
				this.Log().Error($"Bridged WebResourceRequested request failed for {request.Url}", ex);
			}
			SendNativeResourceError(request.Id, ex.Message);
		}
	}

	private static async Task<NativeResourceResult> ReadNativeResourceResponseAsync(NativeWebResourceResponse response)
	{
		var body = Array.Empty<byte>();
		if (response.Content is not null)
		{
			await using var stream = response.Content.AsStreamForRead();
			using var buffer = new MemoryStream();
			await stream.CopyToAsync(buffer).ConfigureAwait(false);
			body = buffer.ToArray();
		}

		var headers = new List<string[]>();
		foreach (var header in response.Headers)
		{
			headers.Add([header.Key, header.Value]);
		}

		return new NativeResourceResult(response.StatusCode, response.ReasonPhrase ?? string.Empty, headers, body);
	}

	private async Task<NativeResourceResult> ProxyNativeResourceAsync(Uri originalUri, NativeResourceRequest request)
	{
		if (request.Method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)
			&& request.Headers.Any(h => h.Key.Equals("Access-Control-Request-Method", StringComparison.OrdinalIgnoreCase)))
		{
			return new NativeResourceResult(204, "No Content", [], []);
		}

		try
		{
			using var message = new HttpRequestMessage(new HttpMethod(request.Method), originalUri);
			foreach (var header in request.Headers)
			{
				if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
					|| header.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)
					|| header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)
					|| header.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
					|| header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value) && message.Content is not null)
				{
					message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
				}
			}

			if (request.Body.Length > 0)
			{
				message.Content = new ByteArrayContent(request.Body);
				foreach (var header in request.Headers)
				{
					if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
						&& !message.Headers.Contains(header.Key)
						&& !header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
						&& !header.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)
						&& !header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)
						&& !header.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
					{
						message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
					}
				}
			}

			message.Headers.TryAddWithoutValidation("Referer", originalUri.GetLeftPart(UriPartial.Authority) + "/");
			message.Headers.TryAddWithoutValidation("Origin", originalUri.GetLeftPart(UriPartial.Authority));
			using var upstream = await ProxyClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
			var body = await upstream.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
			var headers = new List<string[]>();
			foreach (var header in upstream.Headers.Concat(upstream.Content.Headers))
			{
				headers.Add([header.Key, string.Join(",", header.Value)]);
			}
			return new NativeResourceResult((int)upstream.StatusCode, upstream.ReasonPhrase ?? string.Empty, headers, body);
		}
		catch (Exception ex)
		{
			if (this.Log().IsEnabled(LogLevel.Warning))
			{
				this.Log().Warn($"proxying bridged {originalUri} failed: {ex.Message}");
			}
			return new NativeResourceResult(502, "Bad Gateway", [], []);
		}
	}

	private void SendNativeResourceResult(int id, NativeResourceResult result)
		=> SendNativeResourceMessage(JsonSerializer.Serialize(new
		{
			kind = NativeResourceResponseKind,
			id,
			status = result.StatusCode,
			statusText = result.ReasonPhrase,
			headers = result.Headers,
			body = Convert.ToBase64String(result.Body),
		}));

	private void SendNativeResourceError(int id, string message)
		=> SendNativeResourceMessage(JsonSerializer.Serialize(new
		{
			kind = NativeResourceResponseKind,
			id,
			error = message,
		}));

	private void SendNativeResourceMessage(string payload)
	{
		RunOnGtkThread(() =>
		{
			try
			{
				_webview.RunJavascript($"window.__unoWebResourceBridgeDispatch && window.__unoWebResourceBridgeDispatch({payload});");
			}
			catch (Exception ex)
			{
				if (this.Log().IsEnabled(LogLevel.Warning))
				{
					this.Log().Warn($"Unable to deliver a bridged WebResourceRequested response: {ex.Message}");
				}
			}
		});
	}

	private static async Task ProxyAsync(HttpListenerContext context, Uri originalUri, CancellationToken token)
	{
		if (context.Request.HttpMethod.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)
			&& context.Request.Headers["Access-Control-Request-Method"] is { Length: > 0 })
		{
			context.Response.StatusCode = 204;
			ApplyCors(context);
			context.Response.Close();
			return;
		}

		try
		{
			using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), originalUri);
			foreach (var headerName in context.Request.Headers.AllKeys)
			{
				if (string.IsNullOrEmpty(headerName)
					|| headerName.Equals("Host", StringComparison.OrdinalIgnoreCase)
					|| headerName.Equals("Origin", StringComparison.OrdinalIgnoreCase)
					|| headerName.Equals("Referer", StringComparison.OrdinalIgnoreCase)
					|| headerName.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				if (context.Request.Headers.GetValues(headerName) is { } values)
				{
					request.Headers.TryAddWithoutValidation(headerName, values);
				}
			}

			request.Headers.TryAddWithoutValidation("Referer", originalUri.GetLeftPart(UriPartial.Authority) + "/");
			request.Headers.TryAddWithoutValidation("Origin", originalUri.GetLeftPart(UriPartial.Authority));
			using var upstream = await ProxyClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
			context.Response.StatusCode = (int)upstream.StatusCode;
			foreach (var header in upstream.Headers.Concat(upstream.Content.Headers))
			{
				try
				{
					context.Response.Headers[header.Key] = string.Join(",", header.Value);
				}
				catch (ArgumentException)
				{
					// Restricted headers, see above.
				}
			}

			ApplyCors(context);
			await using var stream = await upstream.Content.ReadAsStreamAsync(token);
			await stream.CopyToAsync(context.Response.OutputStream, token);
			context.Response.Close();
		}
		catch (Exception ex)
		{
			if (typeof(X11NativeWebView).Log().IsEnabled(LogLevel.Warning))
			{
				typeof(X11NativeWebView).Log().Warn($"proxying {originalUri} failed: {ex.Message}");
			}
			try
			{
				context.Response.StatusCode = 502;
				context.Response.Close();
			}
			catch (Exception)
			{
				// The client is already gone; nothing left to report to.
			}
		}
	}

	private sealed record WebResourceFilter(string Uri, CoreWebView2WebResourceContext ResourceContext, CoreWebView2WebResourceRequestSourceKinds SourceKinds)
	{
		public bool MatchesUrl(string url) => Wildcard(Uri, url);

		public bool Matches(string uri, CoreWebView2WebResourceContext context, CoreWebView2WebResourceRequestSourceKinds kinds)
			=> string.Equals(Uri, uri, StringComparison.OrdinalIgnoreCase) && ResourceContext == context && SourceKinds == kinds;

		private static bool Wildcard(string pattern, string url)
		{
			if (string.IsNullOrEmpty(pattern))
			{
				return true;
			}

			var segments = pattern.Split('*');
			var index = 0;
			foreach (var segment in segments)
			{
				if (segment.Length == 0)
				{
					continue;
				}
				var found = url.IndexOf(segment, index, StringComparison.OrdinalIgnoreCase);
				if (found < 0)
				{
					return false;
				}
				index = found + segment.Length;
			}
			return true;
		}
	}

	/// <summary>The loopback endpoint. One per provider; it dies with the provider.</summary>
	private sealed class InterceptServer
	{
		private readonly HttpListener _listener;
		private readonly CancellationTokenSource _cts = new();

		private InterceptServer(X11NativeWebView owner, int port)
		{
			_listener = new HttpListener();
			_listener.Prefixes.Add($"http://*:{port}/");
			_listener.Start();
			_ = Task.Run(() => LoopAsync(owner));
		}

		public int Port { get; private set; }

		public static InterceptServer Start(X11NativeWebView owner)
		{
			var port = FreePort();
			var server = new InterceptServer(owner, port) { Port = port };
			if (owner.Log().IsEnabled(LogLevel.Debug))
			{
				owner.Log().Debug($"WebResourceRequested loopback endpoint on 127.0.0.1:{port}");
			}
			return server;
		}

		private static int FreePort()
		{
			var probe = new TcpListener(IPAddress.Loopback, 0);
			probe.Start();
			var port = ((IPEndPoint)probe.LocalEndpoint).Port;
			probe.Stop();
			return port;
		}

		private async Task LoopAsync(X11NativeWebView owner)
		{
			while (!_cts.IsCancellationRequested)
			{
				HttpListenerContext context;
				try
				{
					context = await _listener.GetContextAsync();
				}
				catch (Exception) when (_cts.IsCancellationRequested)
				{
					return;
				}
				catch (Exception ex)
				{
					if (this.Log().IsEnabled(LogLevel.Warning))
					{
						this.Log().Warn($"loopback endpoint stopped: {ex.Message}");
					}
					return;
				}

				_ = Task.Run(async () =>
				{
					try
					{
						await owner.ServeAsync(context, _cts.Token);
					}
					catch (Exception ex)
					{
						if (this.Log().IsEnabled(LogLevel.Error))
						{
							this.Log().Error("serving an intercepted request failed", ex);
						}
					}
				});
			}
		}
	}

	private sealed record NativeResourceRequest(int Id, string Url, string Method, List<KeyValuePair<string, string>> Headers, byte[] Body);

	private sealed record NativeResourceResult(int StatusCode, string ReasonPhrase, List<string[]> Headers, byte[] Body);

	/// <summary>The request as the app sees it; either the loopback context or the script-message bridge supplies it.</summary>
	private sealed class InterceptedRequest : INativeWebResourceRequest
	{
		public InterceptedRequest(Uri uri, string method, IEnumerable<KeyValuePair<string, string>> headers, byte[] content)
		{
			Uri = uri.AbsoluteUri;
			Method = method;
			Content = new MemoryStream(content, writable: false).AsRandomAccessStream();
			Headers = new InterceptedHeaders(headers);
		}

		public string Uri { get; set; }

		public string Method { get; set; }

		public IRandomAccessStream Content { get; set; }

		public INativeHttpRequestHeaders Headers { get; }
	}

	private sealed class InterceptedHeaders : INativeHttpRequestHeaders
	{
		private readonly List<KeyValuePair<string, string>> _headers;

		public InterceptedHeaders(IEnumerable<KeyValuePair<string, string>> headers)
		{
			_headers = [.. headers];
		}

		public string GetHeader(string name)
			=> string.Join(", ", _headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value));

		public INativeHttpHeadersCollectionIterator GetHeaders(string name)
			=> new InterceptedHeaderIterator(_headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToArray());

		public bool Contains(string name) => _headers.Any(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

		public void SetHeader(string name, string value) => throw new NotSupportedException("A served request cannot be rewritten.");

		public void RemoveHeader(string name) => throw new NotSupportedException("A served request cannot be rewritten.");

		public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _headers.GetEnumerator();

		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}

	private sealed class InterceptedHeaderIterator(string[] values) : INativeHttpHeadersCollectionIterator
	{
		private int _index = -1;

		public object Current => values[_index];

		public bool HasCurrent => _index >= 0 && _index < values.Length;

		public bool MoveNext() => ++_index < values.Length;

		public uint GetMany(object items) => throw new NotSupportedException();
	}

	/// <summary>Event args whose deferral keeps the loopback connection open until the app answers.</summary>
	private sealed class InterceptedArgs(INativeWebResourceRequest request) : INativeWebResourceRequestedEventArgs
	{
		private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private Deferral? _deferral;

		public INativeWebResourceRequest Request { get; } = request;

		public INativeWebResourceResponse? Response { get; set; }

		public CoreWebView2WebResourceContext ResourceContext => WebResourceContextHelper.DetermineResourceContext(Request.Uri);

		public CoreWebView2WebResourceRequestSourceKinds RequestedSourceKind => CoreWebView2WebResourceRequestSourceKinds.All;

		public Deferral GetDeferral()
		{
			_deferral ??= new Deferral(() => _completed.TrySetResult());
			return _deferral;
		}

		/// <summary>Waits for the deferred work, if the handler asked for one.</summary>
		public Task WaitForCompletionAsync(CancellationToken token)
			=> _deferral is null ? Task.CompletedTask : _completed.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
	}
}
