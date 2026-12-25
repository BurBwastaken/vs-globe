#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

uniform sampler2D terrainTexLinear;
uniform float fogDensityIn;
uniform float fogMinIn;
uniform float horizonFog;
uniform vec3 sunPosition;
uniform float dayLight;
uniform vec3 rgbaAmbientIn;

uniform float wideCell;
uniform float under;
uniform float nearEdge;
uniform float sunlight;
uniform float farEdge;
// The last days compared to the yearly average, in the same steps as the temperature of a place
uniform float recentWarmth;
// Next to a polar area there is land on four sides, and these are the lines where this one ends
uniform vec4 leftEnd;
uniform vec4 rightEnd;
uniform vec4 bandEnd;
// The ice on the game's water: colour, and how much of it isn't see-through. And the same for the water
uniform vec4 iceColor;
uniform float waterSolid;
// How much of the sky the game's water mirrors when you look along it. Only another mod does that
uniform float mirror;
// Above 0 while only the depth of open sea is needed, for the mirror of that other mod
uniform float onlySea;
// Above 0 when that mirror also covers far sea
uniform float otherMirror;
// The game's own map of its thick clouds: where its middle is, seen from the camera, and how many squares it has in a row. 0 is no map
uniform sampler2D cloudMap;
uniform vec3 cloudMiddle;
uniform float cloudSquares;
// What colour each square has, and whether that is known
uniform sampler2D cloudColours;
uniform float cloudsInWater;
uniform float globeCurve;
// How dark their shadows are. Under a closed sky everything is the same
uniform float cloudShade;
// From where on there is haze, light on slopes and shadow, and over how many blocks the haze builds up
uniform float airFrom;
uniform float hazeReach;

// How much of the world one dot on the screen covers, for each block it is away
uniform float dotSize;

in vec4 worldPos;
in vec2 flatPos;
centroid in vec3 base;
centroid in float tinted;
in vec4 rgbaFog;
in float fogAmount;
centroid in float brightness;
centroid in float up;
centroid in float relief;
centroid in float thin;
centroid in float height;
centroid in float cold;
centroid in float wet;
in vec3 spot;
flat in int kind;
flat in float twice;

layout(location = 0) out vec4 outColor;
layout(location = 1) out vec4 outGlow;
#if SSAOLEVEL > 0
layout(location = 2) out vec4 outGNormal;
layout(location = 3) out vec4 outGPosition;
#endif

#include vertexflagbits.ash
#include fogandlight.fsh
#include dither.fsh
#include skycolor.fsh
#include colormap.fsh
#include underwatereffects.fsh

// The light on open land. DRT AgX makes its own
vec3 openLight() {
#ifdef DRT_FOG_TRANSPORT
	return drtSunLight;
#else
	return rgbaAmbientIn * sunlight;
#endif
}

// The clouds you see when you look from here into the sky that way. Water shows the same ones upside down, and that is how the other mod
// does it for the water close by. A line over a globe goes up like a bowl, seen from the land
vec4 cloudsThatWay(vec3 look) {
	const float lowest = -62.5, highest = 512.5;
	float eye = -cloudMiddle.y;
	if (cloudsInWater <= 0.0 || cloudSquares <= 0.0 || eye > lowest) return vec4(0.0);
	float flatPart = max(length(look.xz), 0.05), rise = look.y / flatPart, bend = max(globeCurve, 1e-7);
	vec2 way = look.xz / flatPart;
	float from = (sqrt(rise * rise + 4.0 * bend * (lowest - eye)) - rise) / (2.0 * bend);
	float to = min((sqrt(rise * rise + 4.0 * bend * (highest - eye)) - rise) / (2.0 * bend), 25.0 * cloudSquares);
	const int steps = 40;
	// Each dot looks at slightly other places, or there would be stripes
	float shift = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
	float each = (to - from) / float(steps);
	if (each <= 0.0) return vec4(0.0);
	vec4 all = vec4(0.0);
	for (int i = 0; i < steps && all.a < 0.98; i++) {
		float there = from + (float(i) + shift) * each, level = (eye + rise * there + bend * there * there) / 50.0;
		vec2 at = (way * there - cloudMiddle.xz) / 50.0 + 0.5 * cloudSquares - 0.5;
		ivec2 square = ivec2(floor(at));
		vec2 part = smoothstep(0.0, 1.0, at - floor(at));
		for (int corner = 0; corner < 4; corner++) {
			ivec2 step = ivec2(corner & 1, corner >> 1), here = square + step;
			if (here.x < 0 || here.y < 0 || here.x >= int(cloudSquares) || here.y >= int(cloudSquares)) continue;
			vec4 cloud = texelFetch(cloudMap, here, 0);
			if (cloud.r <= 0.0) continue;
			float inside = smoothstep(cloud.b - 0.3, cloud.b + 0.3, level) * (1.0 - smoothstep(cloud.a - 0.3, cloud.a + 0.3, level));
			float share = (step.x == 1 ? part.x : 1.0 - part.x) * (step.y == 1 ? part.y : 1.0 - part.y);
			float thick = share * inside * (1.0 - exp(-cloud.r * each / flatPart / 50.0));
			all += (1.0 - all.a) * thick * vec4(texelFetch(cloudColours, here, 0).rgb, 1.0);
		}
	}
	return all;
}

// How far below the horizon this bit of sea is seen, as a slope
float underHorizon() {
	float flatAway = max(length(worldPos.xz), 1.0), above = max(-height, 0.1);
	// The same bend as in Curve.cs, which only starts a bit away from here
	float bend = max(globeCurve, 1e-9), flatPart = 8.0;
	float last = min(sqrt(above / bend + flatPart * flatPart), 0.97 * farEdge), beyond = max(0.0, last - flatPart);
	return -worldPos.y / flatAway - (above + bend * beyond * beyond) / last;
}

// The sky in the water, where the game's own water ends that does the same
vec3 mirrored(vec3 water, float ice, float away, float fog) {
	// The mirror of the other mod ends where the game's water begins to fade out, long before that water is gone
	float edge = mirror * smoothstep(0.755, 0.785, away / viewDistance);
	vec3 look = normalize(worldPos.xyz);
	// If it covers far sea too: it mirrors what is on the screen, so at the sides there are holes in it. Close to the horizon the sea is
	// nearly as bright as the sky, and there you would see them. So it has a bit of sky in it already
	edge = max(edge, otherMirror * (1.0 - smoothstep(0.02, 0.18, underHorizon())) * smoothstep(0.9, 1.3, away / viewDistance));
	if (edge <= 0.0) return water;
	float part = edge * pow(1.0 - clamp(-look.y, 0.0, 1.0), 5.0) * (1.0 - fog) * (1.0 - ice);
	if (part < 0.004) return water;
	vec4 skyColor = vec4(1.0), skyGlow = vec4(1.0);
	getSkyColorAt(vec3(look.x, abs(look.y), look.z), sunPosition, 0.25, clamp(dayLight, 0.0, 1.0), horizonFog, skyColor, skyGlow);
	vec4 clouds = cloudsThatWay(vec3(look.x, abs(look.y), look.z));
	return mix(water, (skyColor.rgb * (1.0 - clouds.a) + clouds.rgb) * mix(vec3(1.0), water, 0.2), part);
}

// How much you see of the game's water and how much of the ground below it. Flat over the water you only see the water
float waterCover(float facing) {
	float cover = waterSolid * (0.8 * facing + max(0.0, waterSolid - 0.4));
#ifdef FOAMEFFECT
#if FOAMEFFECT > 0
	cover += 0.02 / clamp(facing, 0.5, 1.0);
#else
	cover = waterSolid * (0.8 * facing + waterSolid);
#endif
#endif
	return clamp(cover, 0.0, 1.0);
}

// The game's sea is see-through, with ice on it where it is cold, and close to its end first the water fades out and then the ice.
// Far sea looks like all of that together, and below the part that fades like what is still missing. So nothing changes there
vec3 waterLook(vec3 water, float ice, float away) {
	float fog = clamp(fogAmount - 50.0 * getUnderwaterMurkiness(), 0.0, 1.0);
	float bright = 1.0 + max(0.0, shadowIntensity * 2.0 - 1.66) / 1.5;
	vec3 light = openLight();
#ifdef DRT_FOG_TRANSPORT
	// Its water doesn't fade out at the end, and the air comes later
	fog = 0.0;
#endif
	// Little waves make it a bit lighter
	vec3 surface = mix(water + 0.025 * (light.r + light.g + light.b) / 3.0, rgbaFog.rgb, fog);
	vec3 ground = mix(vec3(0.17, 0.165, 0.15) * light, rgbaFog.rgb, fog);
	vec3 frozen = mix(iceColor.rgb * light * 0.95 * bright, rgbaFog.rgb, fog);

	float across = normalize(vec3(worldPos.x, worldPos.y - 3.5, worldPos.z)).y;
	float facing = clamp(0.01 + 4.5 * pow(1.0 + across, 3.0), 0.2, 1.5);
	float all = min(1.0, waterCover(facing) + fog), iced = iceColor.a * ice;
	vec3 whole = mirrored(mix(mix(ground, surface, all), frozen, iced), iced, away, fog);
#ifdef DRT_FOG_TRANSPORT
	return whole;
#endif

	float part = away / viewDistance;
	// From under water, and in fog as thick as that, there is nothing below it to see. Taking the fog away again would leave black
	if (part > 0.86 || nearEdge < 0.7 * viewDistance || cameraUnderwater > 0.0 || fog > 0.99) return whole;
	float left = min(facing, 20.0 * (1.05 - part) - 5.0);
	float over = left < 0.00625 ? 0.0 : min(1.0, waterCover(left) + fog), icedOver = iced * clamp(17.0 - 20.0 * part, 0.0, 1.0);
	vec3 below = (whole - frozen * icedOver) / max(1.0 - icedOver, 0.05);
	below = (below - surface * over) / max(1.0 - over, 0.05);
	return mix(clamp(below, vec3(0.0), vec3(1.0)), whole, smoothstep(0.85, 0.99, fog));
}

float cloudAt(ivec2 square) {
	if (square.x < 0 || square.y < 0 || square.x >= int(cloudSquares) || square.y >= int(cloudSquares)) return 0.0;
	vec4 cloud = texelFetch(cloudMap, square, 0);
	return 1.0 - exp(-cloud.r * clamp(cloud.a - cloud.b, 0.0, 4.0) * 0.8);
}

// How much of the sun the clouds take away here. The light comes in at an angle, so the shadow isn't right below the cloud
float cloudShadow() {
	if (cloudSquares <= 0.0 || cloudShade <= 0.0) return 0.0;
	vec2 there = flatPos + sunPosition.xz * (cloudMiddle.y - height) / max(sunPosition.y, 0.25);
	vec2 at = (there - cloudMiddle.xz) / 50.0 + 0.5 * cloudSquares - 0.5;
	ivec2 square = ivec2(floor(at));
	vec2 part = smoothstep(0.0, 1.0, at - floor(at));
	return cloudShade * mix(mix(cloudAt(square), cloudAt(square + ivec2(1, 0)), part.x), mix(cloudAt(square + ivec2(0, 1)), cloudAt(square + ivec2(1, 1)), part.x), part.y);
}

void main()
{
	if (twice > 0.5) discard;
	float away = length(flatPos);
	if (away < nearEdge || away > farEdge) discard;
	if (min(min(dot(flatPos, leftEnd.xy) + leftEnd.z, dot(flatPos, rightEnd.xy) + rightEnd.z), dot(flatPos, bandEnd.xy) + bandEnd.z) < 0.0) discard;

	// Where the land behind it takes over, it goes over into that one little square after the other
	if (under > 0.0 && wideCell <= 0.0) {
		vec2 square = floor(spot.xz / 8.0);
		if (smoothstep(0.86, 0.99, away / under) > fract(sin(dot(square, vec2(12.9898, 78.233))) * 43758.5453)) discard;
	}

	vec4 color = vec4(base, 1.0);
	color.rgb = mix(color.rgb, getColorMapped(terrainTexLinear, color).rgb, tinted);

	// Snow lies where it has been freezing for days, and water freezes over a bit later
	float freezing = 0.333 - (cold + recentWarmth);
	bool water = (kind & 1) != 0;
	// Every piece of the sea has short sides that go down, so there are no gaps between them. From under water you would see those
	if (water && up < 0.5 && cameraUnderwater > 0.0) discard;
	// Salt water doesn't freeze. Where it is coldest the land is made with ice on the water, and that only melts slowly once somebody is
	// there. So it stays until it is really warm, from 8 to 14 degrees
	bool frozen = (kind & 4) != 0 || (kind & 16) != 0 && cold < 0.083;
	float ice = frozen ? smoothstep(-0.233, -0.133, freezing) : (kind & 24) != 0 ? 0.0 : smoothstep(0.02, 0.05, freezing);
	float snow = water ? ice : smoothstep(-0.04 * thin, 0.03 + 0.05 * thin, freezing + 0.02 * (1.0 - thin) * (valuenoise(vec3(spot.xz / 9.0, 1.0)) - 0.5)) * smoothstep(0.1, 0.3, wet);
	if (onlySea > 0.0) {
		if (!water || ice > 0.5 || underHorizon() < 1.5 * dotSize) discard;
		outColor = vec4(1.0);
		return;
	}
	float murkiness = getUnderwaterMurkiness();
	// The game's land has none of this, so it has to come in slowly
	float beyond = smoothstep(airFrom, airFrom + 700.0, away);
	float shade = cloudShadow() * beyond;
	// Steps and spots that are thinner than a dot would come and go with every move, so only their average is left
	float covered = dotSize * length(worldPos.xyz), tiny = max(smoothstep(0.4, 1.6, covered), thin);
	if (water) {
		outColor = vec4(waterLook(color.rgb, snow, away) * (1.0 - 0.6 * shade), 1.0);
#ifdef DRT_FOG_TRANSPORT
		outColor = applySpheresFog(drtApplyAirFog(outColor, worldPos.xyz, false), 0.0, worldPos.xyz);
#else
		outColor = applySpheresFog(outColor, fogAmount, worldPos.xyz);
#endif
#ifdef WORLDFOG
		outColor = applyWorldFog(outColor, worldPos.xyz);
#endif
	} else {
		// No two blocks look the same, and there is shade between the leaves. Further away that gets too small to see
		float detail = 1.0 - smoothstep(1200.0, 3000.0, away);
		if (detail > 0.0) {
			bool leaves = (kind & 2) != 0;
			float small = leaves ? 2.3 : 5.0, big = leaves ? 5.1 : 13.0;
			float rough = (valuenoise(spot / small + 0.37) - 0.5) * (1.0 - smoothstep(0.25, 0.6, covered / small)) + (valuenoise(spot / big + 7.7) - 0.5) * (1.0 - smoothstep(0.25, 0.6, covered / big));
			color.rgb *= 1.0 + rough * (leaves ? 0.3 : 0.1) * detail;
		}
		color.rgb = mix(color.rgb, vec3(0.93, 0.95, 0.98) * openLight(), snow * mix(smoothstep(0.3, 0.7, up), 1.0, tiny));
		color.rgb *= mix(1.0, relief, beyond) * (1.0 - shade);
		outColor = applyFogAndShadowFromBrightness(color, clamp(fogAmount - 50.0 * murkiness, 0.0, 1.0), mix(brightness, 0.87, 0.85 * tiny), worldPos.xyz);
	}

	// Air in between, as bright as the sky behind it: blue at noon, warm where the sun goes down. And the very end melts into the sky
	float haze = 1.0 - exp(-max(0.0, away - airFrom) / hazeReach), end = smoothstep(0.8, 1.0, away / farEdge);
#ifdef DRT_FOG_TRANSPORT
	// It has air of its own, all the way
	haze = 0.0;
#endif
	// The game's fog doesn't get any thicker after 250 blocks, because it shows nothing further away. In a sandstorm or thick fog a bit of
	// every hill up to the horizon would show through. The same as in SeaMirror.cs
	float thick = max(0.0, fogDensityIn - 0.002);
	haze = 1.0 - (1.0 - haze) * exp(-280.0 * thick * thick * max(0.0, away - max(250.0, nearEdge)));
	if (haze + end > 0.002) {
		vec4 skyColor = vec4(1.0), skyGlow = vec4(1.0);
		getSkyColorAt(worldPos.xyz, sunPosition, 0.25, clamp(dayLight, 0.0, 1.0), horizonFog, skyColor, skyGlow);
		outColor.rgb = mix(outColor.rgb, skyColor.rgb, 1.0 - (1.0 - haze) * (1.0 - end));
	}
	outColor.rgb = applyUnderwaterEffects(outColor.rgb, murkiness);
	outColor.a = 1.0;
	outGlow = vec4(0.0, 0.0, 0.0, 1.0);
#if SSAOLEVEL > 0
	outGNormal = vec4(0.0);
	outGPosition = vec4(0.0, 0.0, 0.0, 2.0);
#endif
}
