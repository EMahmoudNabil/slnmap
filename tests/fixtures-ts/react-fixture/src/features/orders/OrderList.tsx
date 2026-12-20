import { useState } from 'react';
import { useOrders } from '@/hooks';
import { OrderRow } from './OrderRow';

export function OrderList() {
  const orders = useOrders();
  const [filter] = useState('');
  return (
    <ul title={filter}>
      {orders.map((o) => (
        <OrderRow key={o} id={o} />
      ))}
    </ul>
  );
}
