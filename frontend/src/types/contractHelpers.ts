import type { components } from '../generated/api-types';

/** 后端 OpenAPI schema 别名：枚举与 DTO 以生成类型为准，手写侧只保留 UI 需要的收窄。 */
export type ContractSchema<K extends keyof components['schemas']> = components['schemas'][K];

/**
 * 响应 DTO 别名：在生成 schema 上应用两条前端消费约定。
 *  - number|string → number：.NET 10 OpenAPI 为数值字段生成字符串兼容分支，实际 JSON 是数字；
 *  - required-but-nullable → optional：后端必发 null，前端沿用历史上"可省略"的消费方式。
 * 仅用于与后端 schema 完全一致、没有前端收窄/额外 UI 字段的 DTO；需要收窄时用 Omit 包装。
 */
export type NormalizeContractNumber<T> = [NonNullable<T>] extends [string] ? T
  : [NonNullable<T>] extends [number] ? T
  : [NonNullable<T>] extends [string | number] ? Exclude<T, string>
  : T extends readonly (infer U)[] ? NormalizeContractNumber<U>[]
  : T extends object ? { [K in keyof T]: NormalizeContractNumber<T[K]> }
  : T;

type OptionalContractKeys<T> = {
  [K in keyof T]-?: [null] extends [T[K]] ? K : [undefined] extends [T[K]] ? K : never;
}[keyof T];

export type RelaxContractNullables<T> = T extends readonly (infer U)[] ? RelaxContractNullables<U>[]
  : T extends object
    ? { [K in Exclude<keyof T, OptionalContractKeys<T>>]: RelaxContractNullables<T[K]> }
      & { [K in OptionalContractKeys<T>]?: RelaxContractNullables<T[K]> }
    : T;
