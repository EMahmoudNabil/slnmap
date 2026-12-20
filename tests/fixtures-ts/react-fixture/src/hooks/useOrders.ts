import { useCustomers } from './useCustomers';

export function useOrders(): string[] {
  const customers = useCustomers();
  return customers.map((c) => `${c}-1`);
}
