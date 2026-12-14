using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text;
using global::DisplayKit.Data;
using global::DisplayKit.Elements;
using global::DisplayKit.Enums;
using global::DisplayKit.Interfaces;
using UnityEngine;
using UnityEngine.UIElements;
using Utf8Json;
using Utf8Json.Resolvers;

namespace ProjectMER.Features.DisplayKit;

/// <summary>
/// Unity の ProjectMER DisplayKit UI Studio とサーバーランタイムで共有する UI レイアウト定義（<c>.dkui.json</c>）です。
/// </summary>
public sealed class DisplayKitDocument
{
	[DataMember(Name = "schemaVersion")]
	public int SchemaVersion { get; set; } = 1;

	[DataMember(Name = "name")]
	public string Name { get; set; } = "untitled";

	[DataMember(Name = "zone")]
	public string Zone { get; set; } = string.Empty;

	[DataMember(Name = "description")]
	public string Description { get; set; } = string.Empty;

	[DataMember(Name = "sortOrder")]
	public int SortOrder { get; set; } = 20;

	[DataMember(Name = "defaultVisibility")]
	public string DefaultVisibility { get; set; } = "Visible";

	[DataMember(Name = "referenceWidth")]
	public int ReferenceWidth { get; set; } = 1920;

	[DataMember(Name = "referenceHeight")]
	public int ReferenceHeight { get; set; } = 1080;

	[DataMember(Name = "root")]
	public DisplayKitNode Root { get; set; } = new() { Id = "root", Kind = "Element" };

	public static DisplayKitDocument? ParseJson(string json)
	{
		if (string.IsNullOrWhiteSpace(json))
			return null;

		return JsonSerializer.Deserialize<DisplayKitDocument>(
			Encoding.UTF8.GetBytes(json),
			StandardResolver.AllowPrivateExcludeNullCamelCase);
	}

	public static DisplayKitDocument? ParseJson(byte[] utf8Bytes)
	{
		if (utf8Bytes == null || utf8Bytes.Length == 0)
			return null;

		return JsonSerializer.Deserialize<DisplayKitDocument>(
			utf8Bytes,
			StandardResolver.AllowPrivateExcludeNullCamelCase);
	}

	public string ToPrettyJson()
	{
		byte[] raw = JsonSerializer.Serialize(this, StandardResolver.AllowPrivateExcludeNullCamelCase);
		return JsonSerializer.PrettyPrint(raw);
	}
}

/// <summary>
/// SCP:SL 15.0 の DisplayKit がサポートする全スタイルプロパティと 1:1 対応するノード定義です。
/// 未設定（<c>null</c> または空文字）のプロパティは送信されません。
/// </summary>
public sealed class DisplayKitNode
{
	[DataMember(Name = "id")]
	public string Id { get; set; } = string.Empty;

	[DataMember(Name = "kind")]
	public string Kind { get; set; } = "Element"; // "Element" | "Text"

	[DataMember(Name = "content")]
	public string? Content { get; set; }

	// Display
	[DataMember(Name = "opacity")]
	public float? Opacity { get; set; }

	[DataMember(Name = "display")]
	public string? Display { get; set; }

	[DataMember(Name = "visibility")]
	public string? Visibility { get; set; }

	[DataMember(Name = "overflow")]
	public string? Overflow { get; set; }

	// Position
	[DataMember(Name = "positionMode")]
	public string? PositionMode { get; set; }

	[DataMember(Name = "top")]
	public string? Top { get; set; }

	[DataMember(Name = "bottom")]
	public string? Bottom { get; set; }

	[DataMember(Name = "left")]
	public string? Left { get; set; }

	[DataMember(Name = "right")]
	public string? Right { get; set; }

	// Flex
	[DataMember(Name = "flexDirection")]
	public string? FlexDirection { get; set; }

	[DataMember(Name = "flexWrap")]
	public string? FlexWrap { get; set; }

	[DataMember(Name = "flexGrow")]
	public float? FlexGrow { get; set; }

	[DataMember(Name = "flexShrink")]
	public float? FlexShrink { get; set; }

	[DataMember(Name = "flexBasis")]
	public string? FlexBasis { get; set; }

	// Align
	[DataMember(Name = "alignItems")]
	public string? AlignItems { get; set; }

	[DataMember(Name = "justifyContent")]
	public string? JustifyContent { get; set; }

	[DataMember(Name = "alignSelf")]
	public string? AlignSelf { get; set; }

	[DataMember(Name = "alignContent")]
	public string? AlignContent { get; set; }

	// Size
	[DataMember(Name = "width")]
	public string? Width { get; set; }

	[DataMember(Name = "height")]
	public string? Height { get; set; }

	[DataMember(Name = "minWidth")]
	public string? MinWidth { get; set; }

	[DataMember(Name = "maxWidth")]
	public string? MaxWidth { get; set; }

	[DataMember(Name = "minHeight")]
	public string? MinHeight { get; set; }

	[DataMember(Name = "maxHeight")]
	public string? MaxHeight { get; set; }

	// Spacing
	[DataMember(Name = "marginTop")]
	public string? MarginTop { get; set; }

	[DataMember(Name = "marginBottom")]
	public string? MarginBottom { get; set; }

	[DataMember(Name = "marginLeft")]
	public string? MarginLeft { get; set; }

	[DataMember(Name = "marginRight")]
	public string? MarginRight { get; set; }

	[DataMember(Name = "paddingTop")]
	public string? PaddingTop { get; set; }

	[DataMember(Name = "paddingBottom")]
	public string? PaddingBottom { get; set; }

	[DataMember(Name = "paddingLeft")]
	public string? PaddingLeft { get; set; }

	[DataMember(Name = "paddingRight")]
	public string? PaddingRight { get; set; }

	// Background
	[DataMember(Name = "backgroundColor")]
	public string? BackgroundColor { get; set; }

	// Border
	[DataMember(Name = "borderTopColor")]
	public string? BorderTopColor { get; set; }

	[DataMember(Name = "borderBottomColor")]
	public string? BorderBottomColor { get; set; }

	[DataMember(Name = "borderLeftColor")]
	public string? BorderLeftColor { get; set; }

	[DataMember(Name = "borderRightColor")]
	public string? BorderRightColor { get; set; }

	[DataMember(Name = "borderTopWidth")]
	public float? BorderTopWidth { get; set; }

	[DataMember(Name = "borderBottomWidth")]
	public float? BorderBottomWidth { get; set; }

	[DataMember(Name = "borderLeftWidth")]
	public float? BorderLeftWidth { get; set; }

	[DataMember(Name = "borderRightWidth")]
	public float? BorderRightWidth { get; set; }

	[DataMember(Name = "borderTopLeftRadius")]
	public string? BorderTopLeftRadius { get; set; }

	[DataMember(Name = "borderTopRightRadius")]
	public string? BorderTopRightRadius { get; set; }

	[DataMember(Name = "borderBottomLeftRadius")]
	public string? BorderBottomLeftRadius { get; set; }

	[DataMember(Name = "borderBottomRightRadius")]
	public string? BorderBottomRightRadius { get; set; }

	// Transform
	[DataMember(Name = "translateX")]
	public string? TranslateX { get; set; }

	[DataMember(Name = "translateY")]
	public string? TranslateY { get; set; }

	[DataMember(Name = "scaleX")]
	public float? ScaleX { get; set; }

	[DataMember(Name = "scaleY")]
	public float? ScaleY { get; set; }

	[DataMember(Name = "rotateDeg")]
	public float? RotateDeg { get; set; }

	[DataMember(Name = "originX")]
	public string? OriginX { get; set; }

	[DataMember(Name = "originY")]
	public string? OriginY { get; set; }

	// Text
	[DataMember(Name = "font")]
	public string? Font { get; set; }

	[DataMember(Name = "fontStyle")]
	public string? FontStyle { get; set; }

	[DataMember(Name = "textAlign")]
	public string? TextAlign { get; set; }

	[DataMember(Name = "whiteSpace")]
	public string? WhiteSpace { get; set; }

	[DataMember(Name = "textOverflow")]
	public string? TextOverflow { get; set; }

	[DataMember(Name = "fontSize")]
	public string? FontSize { get; set; }

	[DataMember(Name = "letterSpacing")]
	public string? LetterSpacing { get; set; }

	[DataMember(Name = "wordSpacing")]
	public string? WordSpacing { get; set; }

	[DataMember(Name = "paragraphSpacing")]
	public string? ParagraphSpacing { get; set; }

	[DataMember(Name = "textColor")]
	public string? TextColor { get; set; }

	[DataMember(Name = "outlineWidth")]
	public float? OutlineWidth { get; set; }

	[DataMember(Name = "outlineColor")]
	public string? OutlineColor { get; set; }

	[DataMember(Name = "shadowOffsetX")]
	public float? ShadowOffsetX { get; set; }

	[DataMember(Name = "shadowOffsetY")]
	public float? ShadowOffsetY { get; set; }

	[DataMember(Name = "shadowBlur")]
	public float? ShadowBlur { get; set; }

	[DataMember(Name = "shadowColor")]
	public string? ShadowColor { get; set; }

	[DataMember(Name = "children")]
	public List<DisplayKitNode>? Children { get; set; }
}

internal static class DisplayKitNodeApplier
{
	public static void BuildIntoCanvas(
		DisplayCanvas canvas,
		DisplayKitDocument document,
		Dictionary<string, IDisplayElement> elementsById,
		IReadOnlyDictionary<string, string>? placeholders)
	{
		canvas.SortOrder = document.SortOrder;
		if (Enum.TryParse(document.DefaultVisibility, true, out CanvasVisibility visibility))
			canvas.DefaultVisibility = visibility;

		// 既定で画面全体を覆うオーバーレイキャンバスにする（Root 側で明示指定があれば上書きされる）
		canvas.Position.Position = Position.Absolute;
		canvas.Position.Top = Length.Pixels(0f);
		canvas.Position.Bottom = Length.Pixels(0f);
		canvas.Position.Left = Length.Pixels(0f);
		canvas.Position.Right = Length.Pixels(0f);
		canvas.Size.Width = Length.Percent(100f);
		canvas.Size.Height = Length.Percent(100f);

		if (document.Root == null)
			return;

		ApplyNodeProperties(
			canvas.Display,
			canvas.Position,
			canvas.Flex,
			canvas.Align,
			canvas.Size,
			canvas.Spacing,
			canvas.Background,
			canvas.Border,
			canvas.Transform,
			canvas.Text,
			document.Root);

		RegisterId(elementsById, document.Root.Id, canvas);

		if (document.Root.Children == null)
			return;

		foreach (DisplayKitNode child in document.Root.Children)
			BuildChildRecursive(canvas, child, elementsById, placeholders);
	}

	private static void BuildChildRecursive(
		IDisplayElement parent,
		DisplayKitNode node,
		Dictionary<string, IDisplayElement> elementsById,
		IReadOnlyDictionary<string, string>? placeholders)
	{
		bool isText = string.Equals(node.Kind, "Text", StringComparison.OrdinalIgnoreCase);

		if (isText)
		{
			string content = ResolvePlaceholders(node.Content ?? string.Empty, placeholders);
			var text = new DisplayText(parent, content);
			ApplyNodeProperties(
				text.Display, text.Position, text.Flex, text.Align, text.Size,
				text.Spacing, text.Background, text.Border, text.Transform, text.Text, node);
			RegisterId(elementsById, node.Id, text);

			if (node.Children != null)
			{
				foreach (DisplayKitNode child in node.Children)
					BuildChildRecursive(text, child, elementsById, placeholders);
			}

			return;
		}

		var box = new DisplayElement(parent);
		ApplyNodeProperties(
			box.Display, box.Position, box.Flex, box.Align, box.Size,
			box.Spacing, box.Background, box.Border, box.Transform, box.Text, node);
		RegisterId(elementsById, node.Id, box);

		if (node.Children != null)
		{
			foreach (DisplayKitNode child in node.Children)
				BuildChildRecursive(box, child, elementsById, placeholders);
		}
	}

	private static void ApplyNodeProperties(
		DisplayData display,
		PositionData position,
		FlexData flex,
		AlignData align,
		SizeData size,
		SpacingData spacing,
		BackgroundData background,
		BorderData border,
		TransformData transform,
		TextData text,
		DisplayKitNode n)
	{
		// Display
		if (n.Opacity.HasValue) display.Opacity = n.Opacity.Value;
		if (TryParseEnum(n.Display, out DisplayStyle ds)) display.Display = ds;
		if (TryParseEnum(n.Visibility, out UnityEngine.UIElements.Visibility vis)) display.Visibility = vis;
		if (TryParseEnum(n.Overflow, out Overflow ov)) display.Overflow = ov;

		// Position
		if (TryParseEnum(n.PositionMode, out Position pos)) position.Position = pos;
		if (TryParseStyleLength(n.Top, out StyleLength top)) position.Top = top;
		if (TryParseStyleLength(n.Bottom, out StyleLength bottom)) position.Bottom = bottom;
		if (TryParseStyleLength(n.Left, out StyleLength left)) position.Left = left;
		if (TryParseStyleLength(n.Right, out StyleLength right)) position.Right = right;

		// Flex
		if (TryParseEnum(n.FlexDirection, out FlexDirection dir)) flex.Direction = dir;
		if (TryParseEnum(n.FlexWrap, out Wrap wrap)) flex.Wrap = wrap;
		if (n.FlexGrow.HasValue) flex.Grow = n.FlexGrow.Value;
		if (n.FlexShrink.HasValue) flex.Shrink = n.FlexShrink.Value;
		if (TryParseStyleLength(n.FlexBasis, out StyleLength basis)) flex.Basis = basis;

		// Align
		if (TryParseEnum(n.AlignItems, out Align ai)) align.AlignItems = ai;
		if (TryParseEnum(n.JustifyContent, out Justify jc)) align.JustifyContent = jc;
		if (TryParseEnum(n.AlignSelf, out Align als)) align.AlignSelf = als;
		if (TryParseEnum(n.AlignContent, out Align ac)) align.AlignContent = ac;

		// Size
		if (TryParseStyleLength(n.Width, out StyleLength w)) size.Width = w;
		if (TryParseStyleLength(n.Height, out StyleLength h)) size.Height = h;
		if (TryParseStyleLength(n.MinWidth, out StyleLength minW)) size.MinWidth = minW;
		if (TryParseStyleLength(n.MaxWidth, out StyleLength maxW)) size.MaxWidth = maxW;
		if (TryParseStyleLength(n.MinHeight, out StyleLength minH)) size.MinHeight = minH;
		if (TryParseStyleLength(n.MaxHeight, out StyleLength maxH)) size.MaxHeight = maxH;

		// Spacing
		if (TryParseStyleLength(n.MarginTop, out StyleLength mt)) spacing.MarginTop = mt;
		if (TryParseStyleLength(n.MarginBottom, out StyleLength mb)) spacing.MarginBottom = mb;
		if (TryParseStyleLength(n.MarginLeft, out StyleLength ml)) spacing.MarginLeft = ml;
		if (TryParseStyleLength(n.MarginRight, out StyleLength mr)) spacing.MarginRight = mr;
		if (TryParseStyleLength(n.PaddingTop, out StyleLength pt)) spacing.PaddingTop = pt;
		if (TryParseStyleLength(n.PaddingBottom, out StyleLength pb)) spacing.PaddingBottom = pb;
		if (TryParseStyleLength(n.PaddingLeft, out StyleLength pl)) spacing.PaddingLeft = pl;
		if (TryParseStyleLength(n.PaddingRight, out StyleLength pr)) spacing.PaddingRight = pr;

		// Background
		if (TryParseColor(n.BackgroundColor, out Color bg)) background.Color = bg;

		// Border
		if (TryParseColor(n.BorderTopColor, out Color btc)) border.TopColor = btc;
		if (TryParseColor(n.BorderBottomColor, out Color bbc)) border.BottomColor = bbc;
		if (TryParseColor(n.BorderLeftColor, out Color blc)) border.LeftColor = blc;
		if (TryParseColor(n.BorderRightColor, out Color brc)) border.RightColor = brc;
		if (n.BorderTopWidth.HasValue) border.TopWidth = n.BorderTopWidth.Value;
		if (n.BorderBottomWidth.HasValue) border.BottomWidth = n.BorderBottomWidth.Value;
		if (n.BorderLeftWidth.HasValue) border.LeftWidth = n.BorderLeftWidth.Value;
		if (n.BorderRightWidth.HasValue) border.RightWidth = n.BorderRightWidth.Value;
		if (TryParseStyleLength(n.BorderTopLeftRadius, out StyleLength btlr)) border.TopLeftRadius = btlr;
		if (TryParseStyleLength(n.BorderTopRightRadius, out StyleLength btrr)) border.TopRightRadius = btrr;
		if (TryParseStyleLength(n.BorderBottomLeftRadius, out StyleLength bblr)) border.BottomLeftRadius = bblr;
		if (TryParseStyleLength(n.BorderBottomRightRadius, out StyleLength bbrr)) border.BottomRightRadius = bbrr;

		// Transform
		if (!string.IsNullOrWhiteSpace(n.TranslateX) || !string.IsNullOrWhiteSpace(n.TranslateY))
			transform.Translate = new Translate(ParseLengthOrFallback(n.TranslateX, Length.Pixels(0f)), ParseLengthOrFallback(n.TranslateY, Length.Pixels(0f)));

		if (n.ScaleX.HasValue || n.ScaleY.HasValue)
			transform.Scale = new Scale(new Vector2(n.ScaleX ?? 1f, n.ScaleY ?? 1f));

		if (n.RotateDeg.HasValue)
			transform.Rotate = new UnityEngine.UIElements.Rotate(Angle.Degrees(n.RotateDeg.Value));

		if (!string.IsNullOrWhiteSpace(n.OriginX) || !string.IsNullOrWhiteSpace(n.OriginY))
			transform.TransformOrigin = new TransformOrigin(
				ParseLengthOrFallback(n.OriginX, Length.Percent(50f)),
				ParseLengthOrFallback(n.OriginY, Length.Percent(50f)));

		// Text
		if (TryParseEnum(n.Font, out FontType font)) text.Font = font;
		if (TryParseEnum(n.FontStyle, out FontStyle fs)) text.FontStyle = fs;
		if (TryParseEnum(n.TextAlign, out TextAnchor ta)) text.Align = ta;
		if (TryParseEnum(n.WhiteSpace, out WhiteSpace ws)) text.Wrap = ws;
		if (TryParseEnum(n.TextOverflow, out TextOverflow to)) text.Overflow = to;
		if (TryParseStyleLength(n.FontSize, out StyleLength fz)) text.FontSize = fz;
		if (TryParseStyleLength(n.LetterSpacing, out StyleLength ls)) text.LetterSpacing = ls;
		if (TryParseStyleLength(n.WordSpacing, out StyleLength wos)) text.WordSpacing = wos;
		if (TryParseStyleLength(n.ParagraphSpacing, out StyleLength ps)) text.ParagraphSpacing = ps;
		if (TryParseColor(n.TextColor, out Color tc)) text.Color = tc;
		if (n.OutlineWidth.HasValue) text.OutlineWidth = n.OutlineWidth.Value;
		if (TryParseColor(n.OutlineColor, out Color oc)) text.OutlineColor = oc;

		if (n.ShadowOffsetX.HasValue || n.ShadowOffsetY.HasValue || n.ShadowBlur.HasValue || !string.IsNullOrWhiteSpace(n.ShadowColor))
		{
			Color shadowCol = TryParseColor(n.ShadowColor, out Color parsed) ? parsed : new Color(0f, 0f, 0f, 0.85f);
			text.TextShadow = new TextShadow
			{
				offset = new Vector2(n.ShadowOffsetX ?? 1f, n.ShadowOffsetY ?? 1f),
				blurRadius = n.ShadowBlur ?? 2f,
				color = shadowCol,
			};
		}
	}

	private static string ResolvePlaceholders(string content, IReadOnlyDictionary<string, string>? placeholders)
	{
		if (string.IsNullOrEmpty(content) || placeholders == null || placeholders.Count == 0)
			return content;

		string result = content;
		foreach (KeyValuePair<string, string> pair in placeholders)
			result = result.Replace("{" + pair.Key + "}", pair.Value ?? string.Empty);

		return result;
	}

	private static void RegisterId(Dictionary<string, IDisplayElement> map, string? id, IDisplayElement element)
	{
		if (!string.IsNullOrWhiteSpace(id))
			map[id!] = element;
	}

	private static bool TryParseEnum<TEnum>(string? raw, out TEnum value) where TEnum : struct
	{
		value = default;
		return !string.IsNullOrWhiteSpace(raw) && Enum.TryParse(raw!.Trim(), ignoreCase: true, out value);
	}

	private static bool TryParseStyleLength(string? raw, out StyleLength value)
	{
		value = default;
		if (string.IsNullOrWhiteSpace(raw))
			return false;

		string s = raw!.Trim();
		if (string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase))
		{
			value = StyleKeyword.Auto;
			return true;
		}

		if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase))
		{
			value = StyleKeyword.None;
			return true;
		}

		if (s.EndsWith("%", StringComparison.Ordinal))
		{
			if (float.TryParse(s.Substring(0, s.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
			{
				value = Length.Percent(pct);
				return true;
			}

			return false;
		}

		if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase))
			s = s.Substring(0, s.Length - 2);

		if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float px))
		{
			value = Length.Pixels(px);
			return true;
		}

		return false;
	}

	private static Length ParseLengthOrFallback(string? raw, Length fallback)
	{
		if (string.IsNullOrWhiteSpace(raw))
			return fallback;

		string s = raw!.Trim();
		if (s.EndsWith("%", StringComparison.Ordinal) &&
		    float.TryParse(s.Substring(0, s.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
		{
			return Length.Percent(pct);
		}

		if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase))
			s = s.Substring(0, s.Length - 2);

		return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
			? Length.Pixels(px)
			: fallback;
	}

	public static bool TryParseColor(string? raw, out Color color)
	{
		color = default;
		if (string.IsNullOrWhiteSpace(raw))
			return false;

		string s = raw!.Trim();
		return s.StartsWith("#", StringComparison.Ordinal) && ColorUtility.TryParseHtmlString(s, out color);
	}
}
