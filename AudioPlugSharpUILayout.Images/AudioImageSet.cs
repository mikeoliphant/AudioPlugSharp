using ImageSheetProcessor;

namespace AudioPlugSharpUILayout.Images;

/// <summary>
/// The audio controls' images: white SVGs (so they tint). Names get the "Audio." prefix (see AudioTextures), so they
/// don't clash with a plugin's own images.
/// </summary>
public class AudioImageSet : ImageSet
{
    public override void AddImages(ImageSetBuilder images)
    {
        images.NamePrefix = "Audio.";
        images.ForceWhite = true;

        // Nine-patches: corners are (size / 2) - 1 pixels, with a straight pixel between each corner's curve and the
        // 2-pixel middle (see UILayout's NinePatchWrapper), an even number of pixels at every density.
        images.AddNinePatch("MeterBackground");
        images.AddNinePatch("MeterBar");

        // Knobs: shadow, body, highlight, ring and pointer the same size, layered and centered (the pointer rotated
        // about its center).
        images.AddSvg("KnobShadow");
        images.AddSvg("KnobBody");
        images.AddSvg("KnobHighlight");
        images.AddSvg("KnobRing");
        images.AddSvg("KnobPointer");

        // Switches: lamps shaded in gray, so the shading is kept (the lamp color tints it).
        images.ForceWhite = false;

        images.AddSvg("SwitchOn", 32);
        images.AddSvg("SwitchOff", 32);
    }
}
