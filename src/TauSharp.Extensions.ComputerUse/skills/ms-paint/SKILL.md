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

## Plan the whole picture first

Write down every shape with its position, size and color, from back to front: what is drawn later covers what is below. Use most of the canvas. Then draw it in one or two calls with all steps, not one call per shape. 40 steps in a call are fine and take about 20 seconds.

## Filled shapes: the fastest way

An oval, rectangle, triangle and so on is one drag, already filled. Prefer them to lines wherever they fit.

Once, before the first shape:

1. Click the shape, for example "Oval". Only then are the next buttons enabled.
2. Click "Shape fill". The answer lists the entries of its menu. Click "Solid fill". Leave the outline as it is: without one, and with white as color 2, a shape is invisible.

For each color:

1. Click the position of Color 2, then the color for the **fill**.
2. Click the position of Color 1, then the color for the **outline**. Color 1 must be the last one clicked: the one that is active is always the outline.
3. For each shape with these colors: drag from one corner of its box to the opposite one, then **click the shape's button, such as "Oval", again**.

That last click finishes the shape. Without it the shape stays selected in a dashed box: the next color changes it, and a drag that starts in the box moves it. An empty dashed box is a shape without visible colors, not a failed drag.

## Lines and free shapes

- Click "Brushes", choose the color with Color 1 active, and use the action `draw`. A curve needs a point about every 10 pixels, a circle about 24 points. Work the points out yourself; no script is needed.
- The slider "Size" at the left edge is there while a brush is chosen. Use the action `set` with `target` "Size" and `value`: 2 for whiskers and mouths, 8 to 20 for thick lines. Up to about 20 that is the width in pixels, above it grows faster. The answer has the exact width. Do not click the slider.
- To fill a free shape, draw its outline closed, with the last point on the first one, and in a color that differs from what is around it. Then click "Fill", the color, and a point inside. If the outline has a gap, the color runs over the whole picture: press `ctrl+z` and close the gap.
- "Eraser" and "Fill" are close to each other. Click them by name.

## Check and finish

A look at the picture is slow: often 10 seconds or more, while 40 steps take 20. So:

- Do not look after each part. Give `look` with the last call of the drawing only, with one question about the whole picture: "Which of these is missing or in the wrong place: ...?" Correct what is wrong in one call. Then you are finished, without another look.
- Which tool is on, both colors and the brush size are in the list of controls that changed after each call. Never ask the picture for them.
- The model that reads the picture is not exact with colors, outlines and tiny details such as whiskers or a highlight in an eye. When the steps were done with the right tool and colors, trust them.

`ctrl+z` takes back the last step. Do not save unless the user asked for it. Offer it at the end.
