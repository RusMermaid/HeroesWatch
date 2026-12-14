# Interface textures

The brown interface textures are unchanged copies of the assets used by the Heroes 3 wiki H3CSS theme. They are served locally by the website; the CSS does not hotlink external images. Original image rights remain with their respective owners.

| Local file | Original source | SHA-256 |
| --- | --- | --- |
| `wwwroot/images/hwwoam-background-light.png` | [Leather.png](https://heroes.thelazy.net/images/3/3d/Leather.png) | `f8b550a9d63c4e1b8a063eb04235aa0479762b9143751371d62cfb297bf02583` |
| `wwwroot/images/hwwoam-background-dark.png` | [Leather-dark.png](https://heroes.thelazy.net/images/2/2a/Leather-dark.png) | `8492bfc2da60762127c33951b982fa04d48790e61601bcd969fb9bf4b686052e` |
| `wwwroot/images/hwwoam-sand.webp` | Heroes III Complete, `H3sprite.lod` → `SANDTL.DEF`, sand frames `tsab000.pcx`–`tsab007.pcx` and `tsab010.pcx`–`tsab013.pcx` | `b192a3cfcb3148647057419bd0368a730ff307d72858b5b1c5d92c393c9000e5` |

The 128 × 128 sand texture preserves the original tiles’ hue and grain at native scale. Their colors are muted and the deepest shadows are softened for legibility. The tile edges are feathered for seamless repetition over light backgrounds.

## Delivery

The two leather PNGs above remain the originals. The stylesheets use lossless WebP copies with identical decoded RGBA pixels. To regenerate, run `cwebp -lossless -exact -z 9 source.png -o target.webp`. Update the SHA-256 URL version in `site.css` when a CSS asset changes. The navigation tests verify each version against the file.

The lead showcase poster is available at 480, 768, 960 and 1280 pixels wide. The original 1280-pixel WebP remains the fallback. The smaller files use `dwebp` followed by `cwebp -sharp_yuv -q 88 -m 6 -resize WIDTH 0`. Add available variants to the video entry’s `PosterSizes`. The masthead and news lists share a separate thumbnail.

The Google sign-in mark is a local 48-pixel WebP rendition of [Google’s supplied G](https://developers.google.com/static/identity/images/g-logo.png). See the [provider’s button guidelines](https://developers.google.com/identity/branding-guidelines).

## Heroes Watch masthead

The masthead depicts an original Heroes Watch harbour town. Grove inspired the violet woodland light, Necropolis the gothic belfry, Cove the timber quays, and Castle the stone gate. The lookout carries the brass Spyglass from Heroes III, artifact 53 in VCMI. The desktop and phone WebP files are crops of the same illustration. The 960- and 1440-pixel desktop derivatives use the same proportions and framing as the original 1920-pixel illustration. Decode the original with `dwebp` and use `cwebp -sharp_yuv -q 87 -m 5 -resize WIDTH 0` to regenerate them.
