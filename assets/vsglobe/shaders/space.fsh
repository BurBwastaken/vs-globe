#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

// The whole planet, seen from high above. The planet is a ball with radius 1, straight below the camera
uniform sampler2D planet;
// How far the camera is above the ground of that ball
uniform float above;
// 1 shows all of the globe on the ball. Closer by it is less, so that it goes on where far land ends
uniform float zoom;
uniform float fade;
uniform vec3 sunPosition;
// Where the camera is on the globe (its axis is y), and which way east and north are there
uniform vec3 place;
uniform vec3 east;
uniform vec3 north;
// The same two directions on the map, as x and z
uniform vec2 mapEast;
uniform vec2 mapNorth;
uniform float cloudCover;
uniform float cloudTime;
// The northern and southern lights, where the game has them on the ground: from which latitude on (0 to 1), and where they are strongest
uniform vec2 aurora;
uniform float auroraTime;
// How high the air goes. Close to a planet of the real size it is a thin line
uniform float air;
uniform float cloudsShown;
// Finer pictures of the land around the camera: where their middle is, in blocks to the east and the south, and how wide they are. 0 is none
uniform sampler2D nearSmall;
uniform sampler2D nearBig;
uniform sampler2D nearClose;
uniform vec3 closePlace;
uniform vec3 smallPlace;
uniform vec3 bigPlace;
uniform float around;
// How much narrower land is on the ball than on the map, as long as that has to look the same
uniform float narrow;

in vec3 ray;

layout(location = 0) out vec4 outColor;
layout(location = 1) out vec4 outGlow;
#if SSAOLEVEL > 0
layout(location = 2) out vec4 outGNormal;
layout(location = 3) out vec4 outGPosition;
#endif

float random(vec3 p)
{
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

float noise(vec3 p)
{
	vec3 cell = floor(p), part = p - cell;
	part = part * part * (3.0 - 2.0 * part);
	return mix(
		mix(mix(random(cell), random(cell + vec3(1, 0, 0)), part.x), mix(random(cell + vec3(0, 1, 0)), random(cell + vec3(1, 1, 0)), part.x), part.y),
		mix(mix(random(cell + vec3(0, 0, 1)), random(cell + vec3(1, 0, 1)), part.x), mix(random(cell + vec3(0, 1, 1)), random(cell + vec3(1, 1, 1)), part.x), part.y), part.z);
}

// Clouds are made of blocks, like those of the game
float cloudAt(vec3 spot)
{
	vec3 p = floor(spot * 90.0 + 0.5) / 90.0;
	// Long banks, going around the planet
	p.y *= 1.7;
	p += vec3(cloudTime, 0.0, cloudTime * 0.4);
	float thick = noise(p * 3.5) * 0.4 + noise(p * 8.0 + 7.0) * 0.3 + noise(p * 17.0 + 3.0) * 0.2 + noise(p * 35.0) * 0.1;
	float least = mix(0.66, 0.51, cloudCover);
	return smoothstep(least, least + 0.1, thick);
}

vec3 onGlobe(vec3 normal)
{
	float side = length(normal.xz);
	float angle = min(atan(side, normal.y) * zoom, 3.14159);
	vec2 way = side > 1e-6 ? normal.xz / side : vec2(0.0);
	way = vec2(dot(way, mapEast) * narrow, dot(way, mapNorth));
	float shorter = max(length(way), 1e-6);
	angle *= shorter;
	way /= shorter;
	return place * cos(angle) + (east * way.x + north * way.y) * sin(angle);
}

vec4 finer(sampler2D map, vec3 mapPlace, vec2 there, vec2 right, vec2 down, vec4 land)
{
	vec2 at = (there - mapPlace.xy) / mapPlace.z;
	float inside = 0.5 - max(abs(at.x), abs(at.y));
	return inside <= 0.0 ? land : mix(land, textureGrad(map, at + 0.5, right / mapPlace.z, down / mapPlace.z), smoothstep(0.0, 0.08, inside));
}

vec4 landAt(vec3 spot)
{
	vec4 land = textureLod(planet, vec2(atan(spot.x, spot.z) / 6.2831853, 0.5 - asin(clamp(spot.y, -1.0, 1.0)) / 3.14159265), 0.0);
	if (bigPlace.z <= 0.0 && smallPlace.z <= 0.0) return land;
	vec2 ahead = normalize(place.xz);
	vec2 there = vec2(atan(dot(spot, east), dot(spot.xz, ahead)), asin(clamp(place.y, -1.0, 1.0)) - asin(clamp(spot.y, -1.0, 1.0))) / 6.2831853 * around;
	vec2 right = dFdx(there), down = dFdy(there);
	if (bigPlace.z > 0.0) land = finer(nearBig, bigPlace, there, right, down, land);
	if (smallPlace.z > 0.0) land = finer(nearSmall, smallPlace, there, right, down, land);
	if (closePlace.z > 0.0) land = finer(nearClose, closePlace, there, right, down, land);
	return land;
}

// Curtains of light around the poles. They hang above the ground, so from the side you see them stand
vec3 lights(vec3 look, vec3 middle, float along, float past, vec3 sun)
{
	const float low = 1.006, high = 1.055;
	float outer = sqrt(max(0.0, high * high - past * past));
	// They only show from above them
	float outside = smoothstep(0.06, 0.15, above);
	if (outer <= 0.0 || aurora.x >= 1.0 || outside <= 0.0) return vec3(0.0);
	// From where the look comes in to where it goes down again, or out on the other side
	float from = along - outer, to = past < low ? along - sqrt(low * low - past * past) : along + outer;
	const int steps = 24;
	float part = (to - from) / float(steps);
	// Otherwise you would see each step
	float at = from + part * (0.25 + 0.5 * random(vec3(gl_FragCoord.xy, 3.0)));
	vec3 sum = vec3(0.0);
	for (int i = 0; i < steps; i++, at += part) {
		vec3 there = look * at - middle;
		float far = length(there);
		vec3 normal = there / far;
		float night = 1.0 - smoothstep(-0.2, 0.05, dot(normal, sun));
		if (night <= 0.0) continue;
		vec3 spot = onGlobe(normal);
		float latitude = asin(clamp(abs(spot.y), 0.0, 1.0)) / 1.5707963;
		float wave = noise(spot * 5.0 + vec3(0.0, auroraTime * 0.13, 0.0)) - 0.5;
		float bent = latitude + 0.07 * wave;
		float ring = smoothstep(aurora.x, aurora.y, bent) * (1.0 - 0.9 * smoothstep(aurora.y + 0.03, aurora.y + 0.16, bent));
		if (ring <= 0.003) continue;
		// Thin and bright below, fading out upwards
		float up = (far - low) / (high - low);
		float stand = smoothstep(0.0, 0.06, up) * exp(-3.2 * up);
		float folds = noise(spot * 13.0 + vec3(auroraTime * 0.11, 0.0, -auroraTime * 0.07)) - 0.5;
		float lines = pow(1.0 - abs(sin(bent * 75.0 + folds * 5.0)), 3.0);
		float rays = 0.45 + 0.9 * noise(spot * 70.0 + vec3(auroraTime * 0.35));
		float gaps = smoothstep(0.3, 0.6, noise(spot * 3.5 + vec3(5.0, -auroraTime * 0.05, auroraTime * 0.04)));
		// The game's own colours: green and blue, and red to purple here and there and at the top
		float red = clamp(noise(spot * 4.0 + vec3(auroraTime * 0.06)) * 2.3 - 1.2 + 0.5 * up, 0.0, 0.7);
		sum += vec3(red, clamp(0.85 - red, 0.0, 0.85), 0.5 + 0.15 * red) * night * ring * stand * gaps * rays * (0.12 + lines);
	}
	// Along the edge you look through a lot of it, and it still may not get white
	return 0.95 * outside * (1.0 - exp(-sum * part * 55.0));
}

void main()
{
	vec3 look = normalize(ray);
	vec3 middle = vec3(0.0, -1.0 - above, 0.0);
	float along = dot(look, middle);
	float past = sqrt(max(0.0, dot(middle, middle) - along * along));
	if (along <= 0.0 || past > 1.0 + air * 1.6) discard;

	float soft = max(fwidth(past), 1e-5);
	float solid = 1.0 - smoothstep(1.0 - soft, 1.0 + soft * 0.5, past);
	vec3 color = vec3(0.0);
	vec3 sun = normalize(sunPosition);
	float cover = solid;
	if (solid > 0.0)
	{
		vec3 normal = normalize(look * (along - sqrt(max(0.0, 1.0 - past * past))) - middle);
		vec3 spot = onGlobe(normal);
		vec4 land = landAt(spot);
		float height = dot(normal, sun);
		float day = smoothstep(-0.12, 0.3, height);
		// The sun is reddish where it is low
		vec3 light = mix(vec3(1.0, 0.62, 0.38), vec3(1.0), smoothstep(0.0, 0.35, height)) * day;
		vec3 dark = vec3(0.035, 0.05, 0.09);
		color = land.rgb * (light * 1.05 + dark);
		// The sun in the sea
		float wet = 1.0 - smoothstep(0.55, 0.95, land.a);
		color += wet * light * vec3(1.0, 0.9, 0.7) * 0.45 * pow(max(0.0, dot(reflect(look, normal), sun)), 28.0);
		float shown = cloudsShown;
		if (shown > 0.0)
		{
			// Their shadow falls away from the sun
			vec3 flatSun = sun - normal * height;
			color *= 1.0 - 0.35 * shown * day * cloudAt(onGlobe(normalize(normal + flatSun * 0.012)));
			color = mix(color, vec3(0.96, 0.97, 1.0) * (light + dark * 1.5), 0.9 * shown * cloudAt(spot));
		}
		// Towards the edge you look through more and more air
		float edge = pow(1.0 - max(0.0, dot(normal, -look)), 3.0);
		float much = 0.08 + 0.72 * edge;
		vec3 blue = vec3(0.42, 0.65, 1.0);
		// While you are still in it, it is the same haze as over far land
		float inside = narrow < 1.0 || bigPlace.z > 0.0 ? 1.0 - smoothstep(0.0005, 0.05, above) : 0.0;
		if (inside > 0.0) {
			float away = along - sqrt(max(0.0, 1.0 - past * past));
			much = mix(much, 1.0 - exp(-1.2 * away / sqrt(above * (2.0 + above))), inside);
			blue = mix(blue, vec3(0.66, 0.78, 0.92), inside);
		}
		color = mix(color, blue * (day * 0.95 + 0.02), much);
	}
	if (solid < 1.0)
	{
		vec3 normal = normalize(look * along - middle);
		float lit = smoothstep(-0.25, 0.35, dot(normal, sun));
		float glow = exp(-max(0.0, past - 1.0) / air * 4.0) * lit * 0.85 * (1.0 - smoothstep(1.0 + air, 1.0 + air * 1.6, past));
		color = mix(vec3(0.4, 0.66, 1.0) * (0.25 + 0.75 * lit), color, solid);
		cover = mix(glow, 1.0, solid);
	}
	vec3 glowing = lights(look, middle, along, past, sun);
	float bright = clamp(max(glowing.r, max(glowing.g, glowing.b)), 0.0, 1.0);
	if (bright > 0.0)
	{
		// Light on top of what is there, also next to the planet
		float all = cover + bright * (1.0 - cover);
		color = (color * cover + glowing) / all;
		cover = all;
	}
	cover *= fade;
#ifdef AGX
	// That mod makes the picture darker at the end
	color *= 2.0;
#endif
	outColor = vec4(color, cover);
	outGlow = vec4(0.6 * bright, 0.0, 0.0, cover);
#if SSAOLEVEL > 0
	outGNormal = vec4(0.0, 0.0, 0.0, cover);
	outGPosition = vec4(0.0, 0.0, 0.0, cover);
#endif
}
