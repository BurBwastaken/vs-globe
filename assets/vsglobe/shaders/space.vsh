#version 330 core
#extension GL_ARB_explicit_attrib_location: enable

layout(location = 0) in vec3 position;

uniform mat4 projectionMatrix;
uniform mat4 viewMatrix;
// Nearer things, like your hand and other players, stay in front of the planet
uniform float depthAt;

out vec3 ray;

void main()
{
	vec4 there = inverse(projectionMatrix) * vec4(position.xy, 0.5, 1.0);
	ray = transpose(mat3(viewMatrix)) * (there.xyz / there.w);
	vec4 deep = projectionMatrix * vec4(0.0, 0.0, -depthAt, 1.0);
	gl_Position = vec4(position.xy, deep.z / deep.w, 1.0);
}
