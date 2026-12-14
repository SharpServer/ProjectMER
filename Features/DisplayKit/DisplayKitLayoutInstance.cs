using System;
using System.Collections.Generic;
using global::DisplayKit.Elements;
using global::DisplayKit.Interfaces;
using UnityEngine;
using UnityEngine.UIElements;

namespace ProjectMER.Features.DisplayKit;

/// <summary>
/// <see cref="DisplayKitDocument"/> から生成されたランタイム UI インスタンスです。
/// Unity 側で付けた <c>id</c> を使ってテキスト・色・幅・可視状態を差分更新できます。
/// </summary>
public sealed class DisplayKitLayoutInstance : IDisposable
{
	private readonly Dictionary<string, IDisplayElement> _elementsById;
	private bool _disposed;

	internal DisplayKitLayoutInstance(
		string slotId,
		string? sourceName,
		DisplayCanvas canvas,
		Dictionary<string, IDisplayElement> elementsById,
		Action? onDispose = null)
	{
		SlotId = slotId;
		SourceName = sourceName;
		Canvas = canvas;
		_elementsById = elementsById;
		_onDispose = onDispose;
	}

	private readonly Action? _onDispose;

	public string SlotId { get; }
	public string? SourceName { get; }
	public DisplayCanvas Canvas { get; }
	public bool IsDisposed => _disposed;

	public DisplayElement? GetElement(string id) =>
		!_disposed && _elementsById.TryGetValue(id, out IDisplayElement el) ? el as DisplayElement : null;

	public DisplayText? GetText(string id) =>
		!_disposed && _elementsById.TryGetValue(id, out IDisplayElement el) ? el as DisplayText : null;

	public bool SetText(string id, string text)
	{
		DisplayText? label = GetText(id);
		if (label == null)
			return false;

		if (!string.Equals(label.Content, text, StringComparison.Ordinal))
			label.Content = text;
		return true;
	}

	public bool SetTextColor(string id, Color color)
	{
		DisplayText? label = GetText(id);
		if (label == null)
			return false;

		if (label.Text.Color.value != color)
			label.Text.Color = color;
		return true;
	}

	public bool SetBackground(string id, Color color)
	{
		if (_disposed || !_elementsById.TryGetValue(id, out IDisplayElement el))
			return false;

		if (el is DisplayElement box)
		{
			if (box.Background.Color.value != color)
				box.Background.Color = color;
			return true;
		}

		if (el is DisplayText text)
		{
			if (text.Background.Color.value != color)
				text.Background.Color = color;
			return true;
		}

		return false;
	}

	public bool SetBorderColor(string id, Color color)
	{
		DisplayElement? box = GetElement(id);
		if (box == null)
			return false;

		box.Border.TopColor = color;
		box.Border.BottomColor = color;
		box.Border.LeftColor = color;
		box.Border.RightColor = color;
		return true;
	}

	public bool SetVisible(string id, bool visible)
	{
		if (_disposed || !_elementsById.TryGetValue(id, out IDisplayElement el))
			return false;

		DisplayStyle desired = visible ? DisplayStyle.Flex : DisplayStyle.None;
		if (el is DisplayElement box)
		{
			if (box.Display.Display.value != desired)
				box.Display.Display = desired;
			return true;
		}

		if (el is DisplayText text)
		{
			if (text.Display.Display.value != desired)
				text.Display.Display = desired;
			return true;
		}

		return false;
	}

	public bool SetWidthPercent(string id, float percent)
	{
		DisplayElement? box = GetElement(id);
		if (box == null)
			return false;

		box.Size.Width = Length.Percent(Mathf.Clamp(percent, 0f, 100f));
		return true;
	}

	public bool SetOpacity(string id, float opacity)
	{
		if (_disposed || !_elementsById.TryGetValue(id, out IDisplayElement el))
			return false;

		float clamped = Mathf.Clamp01(opacity);
		if (el is DisplayElement box)
		{
			box.Display.Opacity = clamped;
			return true;
		}

		if (el is DisplayText text)
		{
			text.Display.Opacity = clamped;
			return true;
		}

		return false;
	}

	public void Show()
	{
		if (!_disposed)
			Canvas.Show();
	}

	public void Hide()
	{
		if (!_disposed)
			Canvas.Hide();
	}

	public void Destroy() => Dispose();

	public void Dispose()
	{
		if (_disposed)
			return;

		_disposed = true;
		_onDispose?.Invoke();
		DisplayKitLayoutManager.DestroyCanvasSafe(Canvas);
	}
}
