import './missing-module';

const registry: Record<string, () => JSX.Element> = {};

export function DynamicHost({ Icon, name }: { Icon: () => JSX.Element; name: string }) {
  const Picked = registry[name];
  const load = import(`./pages/${name}`);
  return (
    <div>
      <Icon />
      <Picked />
      {String(load)}
    </div>
  );
}
