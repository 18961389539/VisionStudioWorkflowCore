import { describe, expect, it } from 'vitest';
import type { Edge, Node } from '@xyflow/react';
import { buildTransformComposeChain } from '../components/transformComposeChain';

function node(id: string, typeKey: string, parameters: Record<string, unknown> = {}, label = id): Node {
  return { id, position: { x: 0, y: 0 }, data: { typeKey, parameters, label } };
}

function edge(source: string, target: string, targetHandle: string): Edge {
  return { id: `${source}-${target}-${targetHandle}`, source, target, targetHandle };
}

describe('buildTransformComposeChain', () => {
  const cameraToFixture = node('t1', 'coordinate.transformConstant', { sourceFrame: 'camera', targetFrame: 'fixture' }, '标定 A');
  const fixtureToRobot = node('t2', 'coordinate.transformConstant', { sourceFrame: 'fixture', targetFrame: 'robot', angleDeg: 90 }, '标定 B');

  it('shows the actual outerInner chain for two consecutive transforms', () => {
    const compose = node('compose', 'coordinate.transformCompose', { order: 'outerInner' });
    const chain = buildTransformComposeChain(
      [cameraToFixture, fixtureToRobot, compose],
      [edge('t1', 'compose', 'transformA'), edge('t2', 'compose', 'transformB')],
      compose
    );
    expect(chain.order).toBe('outerInner');
    expect(chain.tooFew).toBe(false);
    expect(chain.mismatch).toBe(false);
    expect(chain.inputFrame).toBe('camera');
    expect(chain.outputFrame).toBe('robot');
    expect(chain.path).toBe('camera -> fixture -> robot');
    expect(chain.segments.map((segment) => [segment.port, segment.from, segment.to, segment.label])).toEqual([
      ['transformA', 'camera', 'fixture', '标定 A'],
      ['transformB', 'fixture', 'robot', '标定 B']
    ]);
  });

  it('reverses the chain for innerOuter and flags adjacent frame mismatch', () => {
    const compose = node('compose', 'coordinate.transformCompose');
    const chain = buildTransformComposeChain(
      [cameraToFixture, fixtureToRobot, compose],
      [edge('t1', 'compose', 'transformA'), edge('t2', 'compose', 'transformB')],
      compose,
      { order: 'innerOuter' }
    );
    expect(chain.order).toBe('innerOuter');
    expect(chain.segments.map((segment) => segment.port)).toEqual(['transformB', 'transformA']);
    expect(chain.mismatch).toBe(true);
  });

  it('reports tooFew when fewer than two transforms are connected', () => {
    const compose = node('compose', 'coordinate.transformCompose');
    const chain = buildTransformComposeChain(
      [cameraToFixture, compose],
      [edge('t1', 'compose', 'transformA')],
      compose
    );
    expect(chain.tooFew).toBe(true);
    expect(chain.segments).toHaveLength(1);
  });

  it('falls back to ? for frames that cannot be derived statically', () => {
    const dynamic = node('crop', 'image.crop', { x: 0, y: 0, width: 10, height: 10 });
    const compose = node('compose', 'coordinate.transformCompose');
    const chain = buildTransformComposeChain(
      [cameraToFixture, dynamic, compose],
      [edge('t1', 'compose', 'transformA'), edge('crop', 'compose', 'transformB')],
      compose
    );
    expect(chain.segments[1].from).toBeUndefined();
    expect(chain.segments[1].to).toBeUndefined();
    expect(chain.path).toContain('?');
  });
});
