---
name: ms-paint
description: Draw or edit a picture in Microsoft Paint with computer use. Read this before the first click in Paint.
---
Written for the Paint of Windows 11. Button names below are the English ones. Paint shows them in the user's language, so use the names from the list of controls.

## Start

1. In one call: `open` with `mspaint`, then `maximize`. Never use `win+up`: it moves a window that is maximized already to the upper half of the screen. Then call `screen` with `controls_only`. Click "Fit to window" at the bottom right if the canvas is small, and read the controls again.
2. The list of controls has the canvas as an `area` with its exact edges, such as `area "Using Brush tool on Canvas" (from 196, 139 to 1082, 637)`. Do not test where it is. Stay about 10 inside of the edges. The name also tells which tool is in use.
3. Note the positions of "Color 1" and "Color 2". Click these two by position, because their names change with the color. Click everything else by name.
4. If the canvas already has a picture that the user did not ask you to change, ask first.

If the window is narrow, tools and shapes are hidden behind buttons such as "Tools" and "Shapes". Maximize it instead of opening them.

## Which way to draw

- **Animals, people, plants, clouds, faces and everything else that is grown or soft: freehand** with "Pencil", as closed outlines that you then fill. An animal put together from ovals and triangles looks clumsy, also its ears, paws and tail.
- **Shapes** such as "Oval" and "Rectangle" only for things that really have that form: a ball, the sun, a wheel, a window, a house.

Plan the whole picture first and use most of the canvas. Write down the outlines with their points, the colors, and one point inside of each area to fill. Then draw it in two or three calls with all steps, not one call per part. 40 steps in a call are fine and take about 12 seconds.

## Freehand: outlines first, then colors

1. **Outlines**, all in one color: click "Pencil", "Black", `set` "Size" to 3, and then one `draw` with `smooth` for each outline. `smooth` makes a soft curve through your points, so 8 to 17 points are enough for a head or a body: one where the direction changes. Give a point twice in a row for a corner, such as the tip of an ear.
2. **Colors**: click "Fill", then for each color click its name and a point inside of every area that gets it.
3. **Small things last**: shapes, and with "Brushes" the eyes, as a `draw` with a single point and "Size" 13, and a white one with "Size" 4 on it as the highlight.

What makes it look good:

- Draw one body part into the next in a single line. The body goes from one side of the head down, around the feet, out into the raised leg and back up to the other side of the head. The ears of a cat are corners in the outline of its head.
- An outline that ends at another one, such as a body at the head, begins and ends exactly on that line, or 2 further. If there is a gap, the color runs over the whole picture: press `ctrl+z`, close the gap and fill again.
- Fill colors only the area up to the next line. So draw from front to back, and let a line that goes behind something end there: the horizon stops at the body and goes on behind it. Do not draw a line through something that covers it.
- Lines divide an area. Each part needs its own click, also a piece of grass between a tail and a body. Points to fill must not be on a line or on a detail such as an eye.
- Fill the background too, for example the sky and the grass. Shapes on top of it, such as a ball, come after that, because a filled shape covers what is below.

Example, a cat's head from 370, 232 to 492, 368 with both ears: `{"action": "draw", "smooth": true, "path": [[370,320],[372,290],[378,232],[378,232],[412,262],[448,262],[482,232],[482,232],[490,290],[492,320],[475,352],[431,368],[388,352],[370,320]]}`. Its body begins at 475, 352 and ends at 388, 352.

A cloud, a bush or curly fur is a row of round bumps: two or three points on each bump, and a corner only where two bumps meet, never at the top. Example, a cloud: `[[400,300],[385,285],[400,270],[415,275],[415,275],[425,248],[450,240],[472,258],[472,258],[495,252],[508,268],[502,282],[502,282],[515,290],[505,300],[505,300],[400,300]]`.

The slider "Size" at the left edge is there while the pencil or a brush is chosen. Use the action `set` with `target` "Size" and `value`: 1 for thin whiskers, 3 for outlines, 8 to 20 for thick lines. Up to about 20 the line is one pixel wider than that, above it grows faster. The answer has the exact width. Do not click the slider.

"Eraser" and "Fill" are close to each other. Click them by name.

## Shapes, for a ball or the sun

A shape is one drag, already filled. Once, before the first one:

1. Click the shape, for example "Oval". Only then are the next buttons enabled.
2. Click "Shape fill". The answer lists the entries of its menu. Click "Solid fill". Leave the outline as it is: without one, and with white as color 2, a shape is invisible.

For each color:

1. Click the position of Color 2, then the color for the **fill**.
2. Click the position of Color 1, then the color for the **outline**. Color 1 must be the last one clicked: the one that is active is always the outline.
3. For each shape with these colors: drag from one corner of its box to the opposite one, then **click the shape's button, such as "Oval", again**.

That last click finishes the shape. Without it the shape stays selected in a dashed box: the next color changes it, and a drag that starts in the box moves it. An empty dashed box is a shape without visible colors, not a failed drag.

## Check and finish

A look at the picture is slow: often 10 seconds or more, while 40 steps take 12. So:

- Do not look after each part. Give `look` with the last call of the drawing only, with one question about the whole picture: "Which of these is missing or in the wrong place: ...?" Correct what is wrong in one call. Then you are finished, without another look.
- Which tool is on, both colors and the brush size are in the list of controls that changed after each call. Never ask the picture for them.
- The model that reads the picture is not exact with colors, outlines and tiny details such as whiskers or a highlight in an eye. When the steps were done with the right tool and colors, trust them.

`ctrl+z` takes back the last step. Do not save unless the user asked for it. Offer it at the end.
