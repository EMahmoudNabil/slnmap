import { memo } from 'react';

export const OrderRow = memo(function OrderRow(props: { id: string }) {
  return <li>{props.id}</li>;
});
