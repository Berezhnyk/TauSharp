---
name: ms-paint
description: Draw or edit a picture in Microsoft Paint with computer use. Read this before the first click in Paint.
---
Written for the Paint of Windows 11. All names below, also "Size" and the colors, are the English ones. Paint shows them in the user's language, and a step with an English name fails there. So take every name for your steps from the list of controls.

If the user describes another way to draw, such as outlines first and then "Fill", keep their picture but draw it as described here, unless they insist: outlines that cross leave white gaps.

## Start

1. In one call: `open` with `mspaint`, then `maximize`. Never use `win+up`: it moves a window that is maximized already to the upper half of the screen. Then call `screen` with `controls_only`. Click "Fit to window" at the bottom right if the canvas is small, and read the controls again.
2. The list of controls has the canvas as an `area` with its exact edges, such as `area "Using Brush tool on Canvas" (from 196, 139 to 1082, 637)`. Do not test where it is. Stay inside of the edges. The name also tells which tool is in use.
3. "Color 1" is active in a new picture, and the colors that you click go there. Never click "Color 2", and never "Edit colors": use one of the 20 colors that are there.
4. If the canvas already has a picture that the user did not ask you to change, ask first.

If the window is narrow, tools and shapes are hidden behind buttons such as "Tools" and "Shapes". Maximize it instead of opening them.

## How to draw

Draw everything with "Pencil" and "Size" 3, as **colored areas from back to front**. One step is one part:

`{"action": "draw", "smooth": true, "fill": "Orange", "outline": "Black", "path": [[300,200],[360,180],[420,200],[430,260],[360,290],[290,260]]}`

The step clicks the color "Orange", colors the inside, clicks "Black" and draws the line around it. The path closes by itself.

- An area covers everything below it. So let parts overlap: the head lies over the top of the body, the body over the end of the tail. Never leave a gap between parts that belong together, and never work out where lines meet.
- `smooth` makes a soft curve through the points, so 8 to 14 points are enough for a head or a body: one where the direction changes. Give a point twice in a row for a corner, such as the tip of an ear.
- Use "fill" without "outline" for parts without a line, such as grass or a cheek.
- Thin things such as stripes, whiskers or blades of grass are a `draw` without "fill": one line each, with their color as "outline". An area is never thinner than the pen, so narrow ones run together.
- "fill" and "outline" are names of color buttons from the list of controls.
- Do not use the tool "Fill" for parts, only for the sky in step 1 below. It stops at every line, and runs out through every gap.
- An animal put together from ovals and triangles looks clumsy. Draw a body with its hips and feet as one part, and the ears of a cat as corners of its head.

## Order of steps

Plan the whole picture first and use most of the canvas: for each part one line with its name, its color and its box (left, top, right, bottom), and check that the boxes of parts that belong together overlap. Then work out the points inside of each box, and give all steps in one or two calls. 40 steps in a call are fine and take less than a minute.

1. **Sky**: click "Fill", the color, and a point on the empty canvas. All of it becomes sky.
2. Click "Pencil" and `set` "Size" to 8, so that the ground reaches the edges.
3. **Ground**: a `draw` with "fill" and without `smooth`, over the full width of the canvas: `[[left,horizon],[right,horizon],[right,bottom],[left,bottom]]`, 1 inside of the edges. Then `set` "Size" to 3.
4. **Sun, clouds** and other things far away.
5. **Each animal or person, from back to front**: tail, body, belly, legs in front, head, then ears that hang down.
6. **Things in front**, such as the ball, last, so that they cover the paws that touch them.
7. **Faces**: snout, nose, mouth. Mouth and whiskers are a `draw` without "fill", with "outline" "Black".
8. **Eyes**: click "Brushes", `set` "Size" to 13, and for each eye a `draw` with a single point and "outline" "Black". A face from the front or half turned has two eyes, only one from the side has one. Then "Size" 4, and in each eye a point with "outline" "White", a little above and to the right of its middle.

Example: all steps for sky, grass and a sitting cat with a raised paw, on a canvas from 256, 172 to 1024, 604. In this order: tail, body, belly, head, inner ears, nose, mouth, whiskers, eyes.

```
{"action": "click", "target": "Fill"},
{"action": "click", "target": "Light turquoise"},
{"action": "click", "x": 640, "y": 300},
{"action": "click", "target": "Pencil"},
{"action": "set", "target": "Size", "value": 8},
{"action": "draw", "fill": "Lime", "path": [[257,440],[1023,440],[1023,603],[257,603]]},
{"action": "set", "target": "Size", "value": 3},
{"action": "draw", "smooth": true, "fill": "Orange", "outline": "Black", "path": [[370,500],[325,512],[308,490],[314,455],[306,418],[290,421],[294,455],[284,492],[300,530],[370,538]]},
{"action": "draw", "smooth": true, "fill": "Orange", "outline": "Black", "path": [[400,330],[364,405],[350,480],[350,540],[376,558],[440,560],[508,556],[516,538],[502,500],[512,455],[560,480],[592,484],[606,466],[588,448],[545,428],[500,385],[465,330]]},
{"action": "draw", "smooth": true, "fill": "White", "outline": "Black", "path": [[400,400],[432,392],[462,402],[470,440],[462,500],[430,512],[402,500],[392,445]]},
{"action": "draw", "smooth": true, "fill": "Orange", "outline": "Black", "path": [[370,320],[372,290],[378,232],[378,232],[412,262],[448,262],[482,232],[482,232],[490,290],[492,320],[475,352],[431,368],[388,352]]},
{"action": "draw", "fill": "Rose", "outline": "Black", "path": [[384,272],[386,247],[404,266]]},
{"action": "draw", "fill": "Rose", "outline": "Black", "path": [[478,272],[476,247],[458,266]]},
{"action": "draw", "fill": "Rose", "outline": "Black", "path": [[424,325],[438,325],[431,331]]},
{"action": "draw", "smooth": true, "outline": "Black", "path": [[407,341],[419,347],[431,339],[431,331],[431,331],[431,339],[443,347],[455,341]]},
{"action": "draw", "outline": "Black", "path": [[398,328],[350,320]]},
{"action": "draw", "outline": "Black", "path": [[464,328],[512,320]]},
{"action": "click", "target": "Brushes"},
{"action": "set", "target": "Size", "value": 13},
{"action": "draw", "outline": "Black", "path": [[411,302]]},
{"action": "draw", "outline": "Black", "path": [[451,302]]}
```

The cat goes from 284, 232 to 606, 560. For your picture, move all its points by the same amount, scale them, and change the form and the colors. For an animal that looks to the other side, mirror x.

A puppy has the same body and tail, but a rounder head without corners, `[[370,310],[376,270],[405,248],[435,248],[464,270],[470,310],[460,350],[420,368],[380,350]]`, and over it two brown ears that hang down: `[[396,254],[360,256],[336,296],[336,342],[352,358],[372,340],[382,300]]` and the same mirrored. Its white snout is a flat oval in the lower half of the face, with a black nose at the top of it.

A circle such as a ball around x, y with radius r has eight points: `[x+r,y]`, `[x+0.7r,y+0.7r]`, `[x,y+r]`, `[x-0.7r,y+0.7r]`, `[x-r,y]`, `[x-0.7r,y-0.7r]`, `[x,y-r]`, `[x+0.7r,y-0.7r]`. Work the numbers out.

A cloud, a bush or curly fur is a row of round bumps: two or three points on each bump, and a corner only where two bumps meet, never at the top. Example, a cloud: `[[400,300],[385,285],[400,270],[415,275],[415,275],[425,248],[450,240],[472,258],[472,258],[495,252],[508,268],[502,282],[502,282],[515,290],[505,300],[505,300]]`.

## Tools

- The slider "Size" at the left edge is there while the pencil or a brush is chosen. Use the action `set` with `target` "Size" and `value`: 3 for areas and lines, 1 for thin whiskers, 8 to 20 for thick lines. Do not click the slider.
- "Eraser" and "Fill" are close to each other. Click them by name.
- To change a part, draw it again: it covers the old one. `ctrl+z` takes back only the last stroke, and an area has many.
- Do not use the buttons for shapes, such as "Oval": a shape stays selected after it is drawn, and the next step changes it. Draw it with a path.

## Check and finish

A look at the picture is slow: often 10 seconds or more, while the steps are fast. So:

- Do not look after each part. Give `look` with the last call of the drawing only, with one question about the whole picture: "Which of these is missing or in the wrong place: ...?" Correct what is wrong in one call. Then you are finished, without another look.
- Which tool is on, both colors and the brush size are in the list of controls that changed after each call. Never ask the picture for them.
- The model that reads the picture is not exact with colors, outlines and tiny details such as whiskers or a highlight in an eye. When the steps were done with the right tool and colors, trust them.

Do not save unless the user asked for it. Offer it at the end.
