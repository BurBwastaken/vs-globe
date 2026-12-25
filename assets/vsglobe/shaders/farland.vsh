#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

layout(location = 0) in vec3 position;
layout(location = 1) in vec4 colorIn;
layout(location = 2) in int flagsIn;

uniform mat4 projectionMatrix;
uniform mat4 modelViewMatrix;
uniform vec4 rgbaFogIn;
uniform vec3 rgbaAmbientIn;
uniform float fogDensityIn;
uniform float fogMinIn;
uniform vec3 lightPosition;

// Where the middle of this square is, seen from the camera, and how it is turned: (x, z) goes to (x * a - z * b, x * b + z * a)
uniform vec3 middle;
uniform vec2 turn;
uniform float size;
// Temperature and rain at the four corners, from 0 to 1: north west, north east, south west, south east
uniform vec4 temperatures;
uniform vec4 rains;
// How much the height counts for the climate, 1 as in the game
uniform float vsglobeCooling;
uniform float sunlight;
// What the sea looks like. What comes under water is sea
uniform vec4 seaColor;
uniform int seaFlags;
// Next to a polar area: the lines where this land ends. Which way is inside (x, z), how far inside the camera is, and over how many
// blocks the land goes down to the sea
uniform vec4 leftEnd;
uniform vec4 rightEnd;
// The same for the line where a polar area that is turned towards you meets the land around it
uniform vec4 bandEnd;
// Land that can be seen in two ways is only drawn where it is nearest. Past both lines of a pair it is open sea. With 0 blocks as the last number there is no line
uniform vec4 nearer0;
uniform vec4 shown0;
uniform vec4 nearer1;
uniform vec4 shown1;
uniform vec4 nearer2;
uniform vec4 shown2;

// Land of a polar area that is made round: where the pole is (x, z), up to how far away all stays where it is, and how much. Below 0
// only the sea is drawn, also where there is land
uniform vec4 rounded;

// Above 0 while this goes to a picture of its own: from where on it measures how far away something is. That makes it exact
uniform float ownNear;

// Above 0 for the land behind far land: how many blocks wide its squares are. Its points are counted in those, and what is behind the
// comma is the climate there. See WideView.cs. And up to where there is far land in front of it
uniform float wideCell;
// The colours of the whole square mixed together, for each corner
uniform mat4 average;
// How strong the bend is, which only the end of this shader knows otherwise
uniform float bent;
uniform float dotSize;
uniform float under;

out vec4 worldPos;
out vec2 flatPos;
centroid out vec3 base;
centroid out float tinted;
out vec4 rgbaFog;
out float fogAmount;
centroid out float brightness;
centroid out float up;
// The same light on ground that isn't level
centroid out float relief;
centroid out float thin;
// Before the globe bends it
centroid out float height;
centroid out float cold;
centroid out float wet;
// Where this is in its square. Patterns stick to that, so they don't move along with the camera
out vec3 spot;
flat out int kind;
// Above 0 for sea that was drawn already
flat out float twice;

#include vertexflagbits.ash
#include shadowcoords.vsh
#include fogandlight.vsh
#include vertexwarp.vsh
#include colormap.vsh

float corners(vec4 v, vec2 at) {
	return mix(mix(v.x, v.y, at.x), mix(v.z, v.w, at.x), at.y);
}

float inside(vec4 end) {
	return dot(flatPos, end.xy) + end.z;
}

float once(vec4 nearer, vec4 shown) {
	if (nearer.w <= 0.0) return 1.0;
	return max(inside(nearer), shown.w > 0.0 ? inside(shown) : -1.0e6) / nearer.w;
}

void main(void)
{
	vec3 here = position;
	vec4 warmth = temperatures, rainfall = rains;
	if (wideCell > 0.0) {
		here.xz = floor(position.xz) * wideCell;
		warmth = vec4(fract(position.x) * 256.0 / 255.0);
		rainfall = vec4(fract(position.z) * 256.0 / 255.0);
	}
	// A hair wider than it is, or the sky shines through between two squares
	vec2 local = (here.xz - vec2(size * 0.5)) * (1.0 + 0.1 / size);
	flatPos = middle.xz + vec2(local.x * turn.x - local.y * turn.y, local.x * turn.y + local.y * turn.x);
	twice = 0.0;
	if (rounded.w > 0.0) {
		// The square around the pole becomes a circle. The same as FarLand.Rounded
		vec2 pole = flatPos - rounded.xy, own = abs(vec2(pole.x * turn.x + pole.y * turn.y, pole.y * turn.x - pole.x * turn.y));
		flatPos = rounded.xy + pole * (1.0 - rounded.w * smoothstep(0.0, 96.0, length(flatPos) - rounded.z) * (1.0 - max(own.x, own.y) / max(length(pole), 1.0)));
		if ((flagsIn & (1 << 19)) != 0 && position.y < seaLevel + 0.5) twice = 1.0;
	}

	float level = position.y;
	vec4 look = colorIn;
	thin = 0.0;
	if (wideCell > 0.0) {
		// How long the piece of land behind one dot of the screen is, on a ball seen from this high
		float there = max(length(flatPos), 1.0), slope = max(-middle.y - seaLevel - bent * there * there, 0.0) / there;
		thin = smoothstep(0.7, 5.0, dotSize * there / max(slope, 0.0005) / wideCell);
		if ((flagsIn & (1 << 19)) == 0) {
			vec2 part = clamp(here.xz / size, 0.0, 1.0);
			look = mix(look, mix(mix(average[0], average[1], part.x), mix(average[2], average[3], part.x), part.y), 0.9 * thin);
		}
	}
	int flags = flagsIn;
	float shore = min(min(inside(leftEnd) / max(leftEnd.w, 0.001), inside(rightEnd) / max(rightEnd.w, 0.001)), inside(bandEnd) / max(bandEnd.w, 0.001));
	shore = min(min(shore, once(nearer0, shown0)), min(once(nearer1, shown1), once(nearer2, shown2)));
	if (shore < 1.0 && level > seaLevel) {
		level = max(seaLevel, seaLevel + (level - seaLevel) * smoothstep(0.0, 1.0, shore));
		if (level < seaLevel + 0.5) {
			level = seaLevel;
			look = seaColor;
			flags = seaFlags | (flagsIn & (7 << 16));
		}
	}
	if (rounded.w < 0.0 && ((flagsIn & (1 << 19)) == 0 || position.y > seaLevel + 0.5)) {
		if (((flagsIn >> 16) & 7) != 0) twice = 1.0;
		level = seaLevel;
		look = seaColor;
		flags = seaFlags;
	}
	vec4 truePos = vec4(flatPos.x, middle.y + level, flatPos.y, 1.0);

	// Up the mountains it is colder and wetter, by the game's own rules
	height = truePos.y;
	float over = (level - seaLevel) * (level > seaLevel ? vsglobeCooling : 1.0);
	float temperature = clamp(corners(warmth, here.xz / size) - over / 1.5 / 255.0, 0.0, 1.0);
	float rain = clamp(corners(rainfall, here.xz / size) + over / 2.0 / 255.0, 0.0, 1.0);
	int colors = (flags & 0x1fff) | (int(temperature * 255.0) << 16) | (int(rain * 255.0) << 24);
	calcColorMapUvs(colors, truePos + vec4(playerpos, 1.0), 1.0, (flags & (1 << 20)) != 0);
	// The game's frost is a fine pattern of white dots. From far away only its average is left
	if (frostAlpha > 0.0) frostAlpha = 0.7;
	cold = temperature;
	spot = here;
	wet = rain;

	// Where the game still draws its own land this stays just below it, also with the corners that are closer than where it starts:
	// a long side between a low and a high corner would stick out of the water. Where the game's land ends it is back up, or you
	// would see a step there
	float away = length(truePos.xz);
	truePos.y -= 2.5 * (1.0 - smoothstep(0.8 * viewDistance, viewDistance, away));
	// It only knows roughly how high the hills are, so it may not stick out above the real ones
	if (wideCell > 0.0) truePos.y -= 12.0 * (1.0 - smoothstep(0.8 * under, under, away));
	worldPos = applyGlobalWarping(truePos);
	gl_Position = projectionMatrix * modelViewMatrix * worldPos;
	// The game's picture ends 3000 blocks away. Squeeze everything further away into the last bit before that
	float depth = gl_Position.w, squeeze = 2000.0;
	if (ownNear > 0.0) {
		// As in FarPicture.cs
		const float furthest = 200000.0;
		gl_Position.z = (depth * (furthest + ownNear) - 2.0 * furthest * ownNear) / (furthest - ownNear);
	} else if (depth > squeeze) {
		vec4 there = projectionMatrix * vec4(0.0, 0.0, -squeeze, 1.0);
		float before = there.z / there.w;
		gl_Position.z = depth * mix(before, 0.99999, 1.0 - squeeze / depth);
	}

	int side = (flags >> 16) & 7;
	vec3 normal = side == 0 ? vec3(0, 1, 0) : side == 1 ? vec3(0, 0, -1) : side == 2 ? vec3(1, 0, 0) : side == 3 ? vec3(0, 0, 1) : vec3(-1, 0, 0);
	normal.xz = vec2(normal.x * turn.x - normal.z * turn.y, normal.x * turn.y + normal.z * turn.x);
	brightness = max(max(0.45, 0.5 + 0.5 * dot(normal, lightPosition)), normal.y * 0.95);
	up = normal.y;
	relief = 1.0;
	if (side == 0 && ((flags >> 19) & 1) == 0) {
		vec2 steep = vec2(((flagsIn >> 24) & 31) - 16, (((flagsIn >> 29) & 7) | ((flagsIn >> 10) & 24)) - 16) / 16.0;
		steep = vec2(steep.x * turn.x - steep.y * turn.y, steep.x * turn.y + steep.y * turn.x);
		vec3 ground = normalize(vec3(-steep.x, 1.0, -steep.y));
		relief = mix(clamp(1.0 + 0.9 * (dot(ground, lightPosition) - lightPosition.y), 0.5, 1.3), 1.0, thin);
	}

	fogAmount = getFogLevel(worldPos, fogMinIn, fogDensityIn);
	rgbaFog = rgbaFogIn;
	vec4 light = applyLight(rgbaAmbientIn, vec4(0.0, 0.0, 0.0, sunlight), 0, vec4(1e6));
	base = look.rgb * light.rgb;
	tinted = look.a;
	kind = flags >> 19;
}
